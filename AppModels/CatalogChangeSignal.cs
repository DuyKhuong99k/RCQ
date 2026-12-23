using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace AppModels;

[Flags]
public enum CatalogArea { Employees = 1, Cards = 2 }

public static class CatalogChangeSignal
{
    public const string Path = "/api/catalog-refresh/changed";
    public const string TimestampHeader = "X-Catalog-Timestamp";
    public const string SignatureHeader = "X-Catalog-Signature";
    public static bool ValidArea(CatalogArea area) => (int)area is >= 1 and <= 3;
    public static bool ValidKey(string? key) => key is { Length: >= 32 };

    public static string Sign(string key, CatalogArea area, long timestamp) => Convert.ToHexString(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"catalog-refresh/v1\n{(int)area}\n{timestamp}"))));

    public static bool Verify(string? key, CatalogArea area, string timestamp, string signature, long now)
    {
        if (!ValidKey(key) || !ValidArea(area) || signature.Length != 64 ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var sent) ||
            sent < now - 60 || sent > now + 60) return false;
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(signature), Convert.FromHexString(Sign(key!, area, sent))); }
        catch (FormatException) { return false; }
    }
}

// Two flags and a single wake-up slot: one large import cannot grow either service's queue.
public sealed class CatalogSignalQueue
{
    private int _pending;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true });
    public void Add(CatalogArea area)
    {
        Interlocked.Or(ref _pending, (int)area);
        _wake.Writer.TryWrite(true);
    }
    public async Task<CatalogArea> ReadBatchAsync(TimeSpan debounce, CancellationToken token)
    {
        while (true)
        {
            await _wake.Reader.ReadAsync(token);
            await Task.Delay(debounce, token);
            var pending = (CatalogArea)Interlocked.Exchange(ref _pending, 0);
            if (CatalogChangeSignal.ValidArea(pending)) return pending;
        }
    }
}
