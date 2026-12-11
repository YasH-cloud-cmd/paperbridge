using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace PaperBridge;

internal sealed class PreparedCache : IDisposable
{
    private const long MaxBytes = 32 * 1024 * 1024;
    private const long TotalBytes = 64 * 1024 * 1024;
    private const int MaxEntries = 4;
    private readonly object gate = new();
    private readonly LinkedList<Entry> entries = new();
    private readonly Timer expiry;
    private bool disposed;

    internal PreparedCache() => expiry = new Timer(_ =>
    {
        lock (gate)
            RemoveExpired();
    }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

    private sealed record Entry(string Key, DateTimeOffset Until, PreparedDocument Document, Dictionary<int, byte[]> Pages, long Bytes);

    public bool Contains(string key)
    {
        lock (gate)
        {
            RemoveExpired();
            var entry = entries.FirstOrDefault(candidate => candidate.Key == key);
            if (entry is null) return false;
            entries.Remove(entry);
            entries.AddLast(entry);
            return true;
        }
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
            if (disposed || until <= DateTimeOffset.UtcNow) return false;
            RemoveExpired();
            var existing = entries.FirstOrDefault(candidate => candidate.Key == key);
            if (existing is not null) entries.Remove(existing);
            while (entries.Count >= MaxEntries || entries.Sum(entry => entry.Bytes) + total > TotalBytes)
                entries.RemoveFirst();
            entries.AddLast(new Entry(key, until, document, pages, total));
            return true;
        }
    }

    public PreparedDocument? Take(string key, string workspace)
    {
        Entry? saved;
        lock (gate)
        {
            RemoveExpired();
            saved = entries.FirstOrDefault(candidate => candidate.Key == key);
            if (saved is null) return null;
            entries.Remove(saved);
        }
        foreach (var (number, bytes) in saved.Pages)
        {
            var plain = ProtectedData.Unprotect(bytes, Context(key, number), DataProtectionScope.CurrentUser);
            try { File.WriteAllBytes(DocumentPreparation.PagePath(workspace, number), plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        return saved.Document;
    }

    private void RemoveExpired()
    {
        var now = DateTimeOffset.UtcNow;
        for (var node = entries.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Until <= now) entries.Remove(node);
            node = next;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            entries.Clear();
        }
        expiry.Dispose();
    }

    private static byte[] Context(string key, int page) => Encoding.UTF8.GetBytes(FormattableString.Invariant($"PaperPrint prepared v1/{key}/{page}"));
}
