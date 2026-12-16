using ViewModels.Repos.Hubs.IServices;

namespace Services;

public static class DeviceSettingsAddress
{
    public static async Task<string?> GetOrRequestAsync(IMayCansService machines, string id,
        Func<string?, bool> isUsable, CancellationToken cancellation = default)
    {
        var address = machines.Find(id)?.IPAddr;
        if (isUsable(address)) return address;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (!await machines.CommandGetDeviceInfos(id).WaitAsync(deadline.Token)) return null;
            while (true)
            {
                address = machines.Find(id)?.IPAddr;
                if (isUsable(address)) return address;
                await Task.Delay(250, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    public static Uri? TryGetWebUri(string? address)
    {
        try { return new Uri(Parse(address), "/"); }
        catch (ArgumentException) { return null; }
    }

    public static Uri Parse(string? address)
    {
        var value = address?.Trim() ?? "";
        if (!value.Contains("://", StringComparison.Ordinal)) value = "http://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host) || Uri.CheckHostName(uri.Host) == UriHostNameType.Unknown
            || !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("Địa chỉ IP/host của cân trống hoặc không hợp lệ. Kiểm tra lại địa chỉ cân.");
        return new Uri(uri, "/api/w/posts");
    }
}
