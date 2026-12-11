using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace PaperBridge;

internal sealed class PreparedCache
{
    private const long MaxBytes = 32 * 1024 * 1024;
    private readonly object gate = new();
    private Entry? entry;
    private readonly Timer expiry;

    internal PreparedCache() => expiry = new Timer(_ =>
    {
        lock (gate)
            if (entry?.Until <= DateTimeOffset.UtcNow) entry = null;
    }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

    private sealed record Entry(string Key, DateTimeOffset Until, PreparedDocument Document, Dictionary<int, byte[]> Pages);

    public bool Contains(string key)
    {
        lock (gate) return entry?.Key == key && entry.Until > DateTimeOffset.UtcNow;
    }

    public bool Store(string key, DateTimeOffset until, PreparedDocument document, string workspace)
    {
        var pages = new Dictionary<int, byte[]>();
        long total = 0;
        foreach (var page in document.Pages)
        {
            var path = DocumentPreparation.PagePath(workspace, page.Number);
            if (total + new FileInfo(path).Length > MaxBytes) return false;
            var plain = File.ReadAllBytes(path);
            try
            {
                var protectedPage = ProtectedData.Protect(plain, Context(key, page.Number), DataProtectionScope.CurrentUser);
                total += protectedPage.Length;
                if (total > MaxBytes) return false;
                pages.Add(page.Number, protectedPage);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        lock (gate)
        {
            if (until <= DateTimeOffset.UtcNow) return false;
            entry = new Entry(key, until, document, pages);
            return true;
        }
    }

    public PreparedDocument? Take(string key, string workspace)
    {
        Entry saved;
        lock (gate)
        {
            if (entry?.Key != key || entry.Until <= DateTimeOffset.UtcNow) return null;
            saved = entry;
            entry = null;
        }
        foreach (var (number, bytes) in saved.Pages)
        {
            var plain = ProtectedData.Unprotect(bytes, Context(key, number), DataProtectionScope.CurrentUser);
            try { File.WriteAllBytes(DocumentPreparation.PagePath(workspace, number), plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        return saved.Document;
    }

    private static byte[] Context(string key, int page) => Encoding.UTF8.GetBytes(FormattableString.Invariant($"PaperPrint prepared v1/{key}/{page}"));
}
