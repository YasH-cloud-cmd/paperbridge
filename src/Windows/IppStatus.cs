using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

internal sealed record SupplyReading(string Name, string Kind, int? Percentage);
internal sealed record DeviceReport(string State, string[] Reasons, string[] ReadyMedia, SupplyReading[] Supplies,
    DateTimeOffset Observed, string Source = "Direct printer IPP response");

internal static class IppStatus
{
    private static readonly string[] fields = ["printer-state", "printer-state-reasons", "media-ready", "marker-names", "marker-types", "marker-levels"];
    private static readonly HttpClient client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public static bool TryLocalUri(string address, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("ipp" or "ipps") ||
            !IPAddress.TryParse(parsed.Host, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0 ||
            parsed.AbsolutePath.Length > 128 || parsed.AbsolutePath == "/" || parsed.Port > 65535 || parsed.Port == 0)
            return false;
        var bytes = ip.GetAddressBytes();
        if (!(bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168))
            return false;
        uri = parsed;
        return true;
    }

    public static async Task<DeviceReport> Query(string address, CancellationToken cancellationToken = default)
    {
        if (!TryLocalUri(address, out var ipp)) throw new ArgumentException("Enter the printer's private LAN IPP address.");
        var transport = new UriBuilder(ipp) { Scheme = ipp.Scheme == "ipps" ? "https" : "http", Port = ipp.Port < 0 ? 631 : ipp.Port }.Uri;
        var requestId = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        using var request = new HttpRequestMessage(HttpMethod.Post, transport) { Content = new ByteArrayContent(Request(ipp, requestId)) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/ipp");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/ipp")
            throw new InvalidOperationException("The printer did not return an IPP status response.");
        using var responseStream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var content = new MemoryStream();
        var buffer = new byte[8192];
        for (int read; (read = await responseStream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0;)
        {
            if (content.Length + read > 128 * 1024) throw new InvalidDataException("The printer status response is too large.");
            content.Write(buffer, 0, read);
        }
        return Parse(content.ToArray(), requestId, DateTimeOffset.UtcNow);
    }

    private static byte[] Request(Uri target, int id)
    {
        using var body = new MemoryStream();
        body.Write([1, 1, 0, 11]);
        Span<byte> data = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(data, id);
        body.Write(data);
        body.WriteByte(1);
        Value(0x47, "attributes-charset", "utf-8");
        Value(0x48, "attributes-natural-language", "en");
        Value(0x45, "printer-uri", target.AbsoluteUri);
        for (var index = 0; index < fields.Length; index++)
            Value(0x44, index == 0 ? "requested-attributes" : "", fields[index]);
        body.WriteByte(3);
        return body.ToArray();

        void Value(byte tag, string key, string value)
        {
            body.WriteByte(tag);
            Pair(key);
            Pair(value);
        }
        void Pair(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            body.WriteByte((byte)(bytes.Length >> 8));
            body.WriteByte((byte)bytes.Length);
            body.Write(bytes);
        }
    }

    internal static DeviceReport Parse(byte[] data, int expectedId, DateTimeOffset observed)
    {
        if (data.Length < 9 || data[0] is < 1 or > 2 || BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2)) >= 0x100 ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4)) != expectedId)
            throw new InvalidDataException("The printer returned invalid or unsuccessful IPP status.");
        var values = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        string? name = null;
        var group = 0;
        var index = 8;
        var ended = false;
        while (index < data.Length)
        {
            var tag = data[index++];
            if (tag == 3) { ended = true; break; }
            if (tag < 0x10) { group = tag; name = null; continue; }
            var encodedName = ReadField();
            var field = ReadField();
            if (encodedName.Length > 0) name = Encoding.ASCII.GetString(encodedName);
            if (group != 4 || name is null || !fields.Contains(name) || field.Length > 256) continue;
            object? value = tag switch
            {
                0x21 or 0x23 when field.Length == 4 => BinaryPrimitives.ReadInt32BigEndian(field),
                0x41 or 0x42 or 0x44 => Encoding.UTF8.GetString(field).Replace("\0", ""),
                _ => null
            };
            if (value is null) continue;
            if (!values.TryGetValue(name, out var list)) values[name] = list = [];
            if (list.Count < 100) list.Add(value);
        }
        if (!ended) throw new InvalidDataException("The IPP response is incomplete.");
        var names = Of<string>("marker-names");
        var kinds = Of<string>("marker-types");
        var levels = Of<int>("marker-levels");
        var supplies = names.Select((label, i) => new SupplyReading(label, kinds.ElementAtOrDefault(i) ?? "unreported",
            levels.Length == names.Length && levels[i] is >= 0 and <= 100 ? levels[i] : null)).ToArray();
        var state = Of<int>("printer-state").FirstOrDefault() switch { 3 => "Idle", 4 => "Processing", 5 => "Stopped", _ => "Unavailable" };
        return new DeviceReport(state, Of<string>("printer-state-reasons"), Of<string>("media-ready"), supplies, observed);

        T[] Of<T>(string key) => values.TryGetValue(key, out var items) ? items.OfType<T>().ToArray() : [];
        ReadOnlySpan<byte> ReadField()
        {
            if (index + 2 > data.Length) throw new InvalidDataException("Truncated IPP field.");
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index));
            index += 2;
            if (index + length > data.Length) throw new InvalidDataException("Truncated IPP value.");
            var result = data.AsSpan(index, length);
            index += length;
            return result;
        }
    }
}
