using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace PaperBridge;

internal sealed class Pairing
{
    private const string Issuer = Loopback.Origin;
    private static readonly string[] SessionFields = ["iss", "aud", "iat", "exp", "jti", "kind", "installationId", "shopId", "origin", "challenge", "keyFingerprint", "browserChallenge"];
    private static readonly string[] PairFields = [.. SessionFields, "pairingHash", "shopLabel"];
    private readonly string identityPath;
    private readonly ECDsaSecurityKey signer;
    private readonly JsonWebTokenHandler verifier = new();
    private readonly object sync = new();
    private Identity identity;
    private PairingCode? pending;
    private readonly Func<string, Task<bool>> confirm;

    private sealed record Identity(Guid InstallationId, byte[] PrivateKey, Guid? Shop);
    internal sealed record PairingCode(string Value, DateTimeOffset Expires);
    internal sealed record Session(DateTimeOffset Expires, string Proof, string BrowserChallenge, Guid Shop, string Origin);

    public bool IsCurrent(Session session)
    {
        lock (sync) return identity.Shop == session.Shop && session.Expires > DateTimeOffset.UtcNow;
    }

    public string SignReceipt<T>(T data)
    {
        using var key = OpenKey();
        var encoded = JsonSerializer.SerializeToUtf8Bytes(data);
        var signature = key.SignData(encoded, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{Base64UrlEncoder.Encode(encoded)}.{Base64UrlEncoder.Encode(signature)}";
    }

    private Pairing(string dataDirectory, ECDsaSecurityKey signer, Func<string, Task<bool>> confirm)
    {
        Directory.CreateDirectory(dataDirectory);
        identityPath = System.IO.Path.Combine(dataDirectory, "installation.dpapi");
        this.signer = signer;
        this.confirm = confirm;
        if (File.Exists(identityPath))
            identity = JsonSerializer.Deserialize<Identity>(ProtectedData.Unprotect(File.ReadAllBytes(identityPath), null, DataProtectionScope.CurrentUser))
                ?? throw new InvalidOperationException("The installation identity could not be read.");
        else
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            identity = new Identity(Guid.NewGuid(), key.ExportPkcs8PrivateKey(), null);
            Save(identity);
        }
        using var installationKey = OpenKey();
        var publicKey = installationKey.ExportSubjectPublicKeyInfo();
        PublicKey = Base64UrlEncoder.Encode(publicKey);
        Fingerprint = Base64UrlEncoder.Encode(SHA256.HashData(publicKey));
    }

    public static Pairing? FromConfiguration(string directory, Func<string, Task<bool>> confirm)
    {
        var installed = Path.Combine(AppContext.BaseDirectory, SignerConfiguration.FileName);
        var cached = Path.Combine(directory, SignerConfiguration.FileName);
        SignerConfiguration config;
        if (File.Exists(cached)) config = SignerConfiguration.Read(cached);
        else if (File.Exists(installed)) config = SignerConfiguration.Read(installed);
        else
        {
            var file = Environment.GetEnvironmentVariable("PAPERBRIDGE_SIGNER_PUBLIC_KEY");
            var keyId = Environment.GetEnvironmentVariable("PAPERBRIDGE_SIGNER_KEY_ID");
            if (file is null && keyId is null) return null;
            if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(keyId))
                throw new InvalidOperationException("The development signer configuration is incomplete.");
            config = new SignerConfiguration(keyId, File.ReadAllText(file));
        }
        var key = config.OpenPublicKey();
        try
        {
            return new Pairing(directory, new ECDsaSecurityKey(key) { KeyId = config.KeyId }, confirm);
        }
        catch { key.Dispose(); throw; }
    }

    public Guid InstallationId => identity.InstallationId;
    public string PublicKey { get; }
    public string Fingerprint { get; }
    public bool IsPaired { get { lock (sync) return identity.Shop.HasValue; } }

    public PairingCode Begin()
    {
        lock (sync)
        {
            pending = new PairingCode(Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24)), DateTimeOffset.UtcNow.AddMinutes(2));
            return pending;
        }
    }

    public async Task<Session?> Authenticate(string token, string challenge,
        System.Threading.CancellationToken cancellationToken = default, string origin = Loopback.Origin)
    {
        if (!Loopback.IsPaperPrintOrigin(origin)) return null;
        using var doc = await VerifyToken(token).ConfigureAwait(false);
        if (doc is null) return null;
        var body = doc.RootElement;
        var kind = Read(body, "kind");
        var required = kind == "pair" ? PairFields : SessionFields;
        if (kind is not ("pair" or "session") || !body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
                .SequenceEqual(required.Order(StringComparer.Ordinal)) ||
            Read(body, "iss") != Issuer || Read(body, "aud") != Loopback.Protocol ||
            Read(body, "installationId") != InstallationId.ToString() || Read(body, "origin") != origin ||
            Read(body, "challenge") != challenge || Read(body, "keyFingerprint") != Fingerprint ||
            !Guid.TryParseExact(Read(body, "shopId"), "D", out var shop) || shop == Guid.Empty ||
            !Guid.TryParseExact(Read(body, "jti"), "D", out var nonce) || nonce == Guid.Empty ||
            !ValidTime(body, out var deadline)) return null;
        var browserChallenge = Read(body, "browserChallenge");
        if (browserChallenge is null || browserChallenge.Length != 43 ||
            browserChallenge.Any(symbol => !(char.IsAsciiLetterOrDigit(symbol) || symbol is '-' or '_')))
            return null;

        if (kind == "pair")
        {
            var label = Read(body, "shopLabel");
            if (label is null || label.Length is < 1 or > 100 || label.Any(char.IsControl)) return null;
            DateTimeOffset codeExpiry;
            lock (sync)
            {
                if ((identity.Shop is Guid existing && existing != shop) || pending is null || pending.Expires <= DateTimeOffset.UtcNow ||
                    Read(body, "pairingHash") != Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(pending.Value))))
                    return null;
                codeExpiry = pending.Expires;
                pending = null;
            }
            if (!await confirm(label).ConfigureAwait(false)) return null;
            lock (sync)
            {
                if (cancellationToken.IsCancellationRequested || (identity.Shop is Guid existing && existing != shop) ||
                    deadline <= DateTimeOffset.UtcNow || codeExpiry <= DateTimeOffset.UtcNow) return null;
                if (!identity.Shop.HasValue)
                {
                    var bound = identity with { Shop = shop };
                    Save(bound);
                    identity = bound;
                }
            }
        }
        else
        {
            lock (sync)
                if (identity.Shop != shop) return null;
        }

        var expires = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds());
        var proofInput = JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = Loopback.Protocol, installationId = InstallationId, shopId = shop, origin,
            browserChallenge, expires = expires.ToUnixTimeSeconds()
        });
        using var key = OpenKey();
        var proof = Base64UrlEncoder.Encode(key.SignData(proofInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        return new Session(expires, proof, browserChallenge, shop, origin);
    }

    public async Task<JsonDocument?> VerifyJobToken(string token, Session session, string kind)
    {
        if (!IsCurrent(session)) return null;
        var doc = await VerifyToken(token).ConfigureAwait(false);
        if (doc is null) return null;
        var body = doc.RootElement;
        if (Read(body, "kind") == kind && Read(body, "installationId") == InstallationId.ToString() &&
            Read(body, "origin") == session.Origin && Read(body, "iss") == Issuer && Read(body, "aud") == Loopback.Protocol &&
            Read(body, "keyFingerprint") == Fingerprint && Read(body, "shopId") == session.Shop.ToString() &&
            Read(body, "browserChallenge") == session.BrowserChallenge &&
            Guid.TryParseExact(Read(body, "jti"), "D", out var nonce) && nonce != Guid.Empty &&
            body.TryGetProperty("iat", out _) && body.TryGetProperty("exp", out _) && ValidTime(body, out _))
            return doc;
        doc.Dispose();
        return null;
    }

    private async Task<JsonDocument?> VerifyToken(string token)
    {
        if (token.Length is < 1 or > 16384 || token.Count(symbol => symbol == '.') != 2) return null;
        var result = await verifier.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = Issuer, ValidAudience = Loopback.Protocol, ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            IssuerSigningKey = signer, ValidateIssuerSigningKey = true, ValidateIssuer = true, ValidateAudience = true,
            RequireAudience = true, RequireSignedTokens = true, RequireExpirationTime = true, ValidateLifetime = true,
            TryAllIssuerSigningKeys = false, ClockSkew = TimeSpan.Zero
        }).ConfigureAwait(false);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken verified || verified.Kid != signer.KeyId ||
            verified.Alg != SecurityAlgorithms.EcdsaSha256) return null;
        var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(verified.EncodedPayload));
        if (!NoDuplicateKeys(payload.RootElement)) { payload.Dispose(); return null; }
        return payload;
    }

    private static bool NoDuplicateKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array) return element.EnumerateArray().All(NoDuplicateKeys);
        if (element.ValueKind != JsonValueKind.Object) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().All(property => names.Add(property.Name) && NoDuplicateKeys(property.Value));
    }

    public void CancelPairing()
    {
        lock (sync) pending = null;
    }

    public void RemoveBinding()
    {
        lock (sync)
        {
            File.Delete(identityPath);
            pending = null;
            CryptographicOperations.ZeroMemory(identity.PrivateKey);
        }
    }

    private static string? Read(JsonElement body, string field) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool ValidTime(JsonElement body, out DateTimeOffset deadline)
    {
        deadline = default;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var issued = body.GetProperty("iat");
        var expiry = body.GetProperty("exp");
        if (issued.ValueKind != JsonValueKind.Number || expiry.ValueKind != JsonValueKind.Number ||
            !issued.TryGetInt64(out var iat) || !expiry.TryGetInt64(out var exp) ||
            iat < now - 120 || iat > now + 60 || exp <= now || exp > iat + 120) return false;
        deadline = DateTimeOffset.FromUnixTimeSeconds(exp);
        return true;
    }

    private ECDsa OpenKey()
    {
        var key = ECDsa.Create();
        try { key.ImportPkcs8PrivateKey(identity.PrivateKey, out _); return key; }
        catch { key.Dispose(); throw; }
    }

    private void Save(Identity value)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        var temporary = identityPath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(encrypted);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, identityPath, overwrite: true);
    }
}
