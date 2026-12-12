using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

internal sealed record SignerConfiguration(string KeyId, string PublicKeyPem)
{
    internal const string FileName = "trusted-signer.json";
    internal const string PublishedPath = "/api/public/bridge-signer";
    internal static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(15);
    private static readonly HttpClient portal = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    public static SignerConfiguration Read(string path)
    {
        if (new FileInfo(path).Length > 4096) throw new InvalidOperationException("The signer configuration is too large.");
        return Parse(File.ReadAllBytes(path));
    }

    private static SignerConfiguration Parse(ReadOnlySpan<byte> bytes) =>
        JsonSerializer.Deserialize<SignerConfiguration>(bytes) ??
        throw new InvalidOperationException("The PaperPrint identity response is empty.");

    internal static async Task Download(string directory)
    {
        using var deadline = new CancellationTokenSource(DownloadTimeout);
        using var response = await portal.GetAsync(Loopback.Origin + PublishedPath, HttpCompletionOption.ResponseHeadersRead,
            deadline.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidOperationException("Website connection is unavailable. Ask the PaperPrint administrator to enable Bridge pairing.");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        var data = new byte[4097];
        var count = await stream.ReadAtLeastAsync(data, data.Length, false, deadline.Token).ConfigureAwait(false);
        if (count == data.Length) throw new InvalidOperationException("The PaperPrint identity response is too large.");
        var configuration = Parse(data.AsSpan(0, count));
        using var key = configuration.OpenPublicKey();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);
        var stage = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(stage, JsonSerializer.SerializeToUtf8Bytes(configuration), deadline.Token).ConfigureAwait(false);
            File.Move(stage, path, overwrite: true);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    public ECDsa OpenPublicKey()
    {
        if (string.IsNullOrWhiteSpace(KeyId) || KeyId.Length > 128 ||
            string.IsNullOrWhiteSpace(PublicKeyPem) || PublicKeyPem.Length > 2048)
            throw new InvalidOperationException("Enter the PaperPrint signer key ID and its P-256 public key.");
        var pem = PublicKeyPem.AsSpan().Trim();
        if (!PemEncoding.TryFind(pem, out var fields) || !pem[fields.Label].SequenceEqual("PUBLIC KEY") ||
            fields.Location.GetOffsetAndLength(pem.Length) != (0, pem.Length))
            throw new InvalidOperationException("Only a single PUBLIC KEY PEM block is accepted.");
        var bytes = Convert.FromBase64String(pem[fields.Base64Data].ToString());
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new InvalidOperationException("The PaperPrint signer must use P-256.");
            return key;
        }
        catch { key.Dispose(); throw; }
    }
}
