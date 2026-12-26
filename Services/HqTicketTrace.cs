using System.Diagnostics;
using System.Threading.Channels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Services;

public enum ScaleTraceMode { Timing, Json }
public enum ScaleTraceDirection { Inbound, Processing, Outbound }

public sealed record ScaleTraceStatus(
    Guid Id, string? Machine, ScaleTraceMode Mode, DateTimeOffset StartedUtc, DateTimeOffset EndsUtc, long Dropped);

public sealed record ScaleTraceEntry(
    DateTimeOffset AtUtc, string Workshop, string Machine, string Route, string? Connection,
    Guid Attempt, string? TicketId, string Stage, double ElapsedMs, string? Detail, string? Json, string? Target)
{
    public ScaleTraceDirection Direction => Stage switch
    {
        "HUB_RX" or "HTTP_REQUEST_JSON" => ScaleTraceDirection.Inbound,
        "HTTP_RESULT" => ScaleTraceDirection.Outbound,
        _ when Stage.Contains("_TX_", StringComparison.Ordinal) => ScaleTraceDirection.Outbound,
        _ => ScaleTraceDirection.Processing
    };
}

public sealed record ScaleTracePage(IReadOnlyList<ScaleTraceEntry> Rows, int Total, int Tickets, int Number, int Count);

public sealed class ScaleTraceJournal
{
    public const int HistoryLimit = 8192;
    public const int PageSize = 100;
    public static ScaleTraceJournal Shared { get; } = new();

    private readonly object gate = new();
    private Capture? active;
    private Queue<ScaleTraceEntry>? history;

    public bool HasActive => Volatile.Read(ref active) != null;

    public bool Targets(string? machine)
    {
        var capture = Volatile.Read(ref active);
        return capture != null && !string.IsNullOrEmpty(machine) &&
            (capture.Machine == null || capture.Machine == machine);
    }

    public ScaleTraceStatus Start(string workshop, string? machine, ScaleTraceMode mode, int minutes)
    {
        if (string.IsNullOrWhiteSpace(workshop) || (machine != null && (string.IsNullOrWhiteSpace(machine) || machine.Length > 100)) ||
            minutes is < 1 or > 60 || !Enum.IsDefined(mode))
            throw new ArgumentException("Chọn cân và thời lượng từ 1 đến 60 phút.");

        lock (gate)
        {
            if (active != null)
                throw new InvalidOperationException("Hub đang ghi một phiên chẩn đoán. Đợi hết phiên hoặc dừng phiên hiện tại.");

            var capture = new Capture(workshop, machine, mode, minutes);
            Volatile.Write(ref active, capture);
            capture.Expiry = new Timer(_ => End(capture), null, TimeSpan.FromMinutes(minutes), Timeout.InfiniteTimeSpan);
            _ = Task.Run(() => ConsumeAsync(capture));
            return capture.GetStatus();
        }
    }

    public ScaleTraceStatus? Status(string workshop)
    {
        var capture = Volatile.Read(ref active);
        return capture?.Workshop == workshop ? capture.GetStatus() : null;
    }

    public bool Stop(string workshop, Guid id)
    {
        var capture = Volatile.Read(ref active);
        return capture?.Workshop == workshop && capture.Id == id && End(capture);
    }

    private bool End(Capture capture)
    {
        lock (gate)
        {
            if (!ReferenceEquals(active, capture)) return false;
            Volatile.Write(ref active, null);
            capture.Expiry?.Dispose();
            capture.Events.Writer.TryComplete();
            return true;
        }
    }

    public HqTicketTrace? Receive(string? workshop, string? machine, string route,
        string? connection = null, string? request = null, string? ticketId = null, bool readTicket = false,
        string stage = "HUB_RX", string? target = null, string? detail = null)
    {
        var capture = Volatile.Read(ref active);
        if (capture == null || string.IsNullOrEmpty(machine) || capture.Workshop != workshop ||
            (capture.Machine != null && capture.Machine != machine) || DateTimeOffset.UtcNow >= capture.EndsUtc)
            return null;

        var trace = new HqTicketTrace(capture, machine, route, connection,
            ticketId ?? (readTicket && request is { Length: <= 8192 } ? HqOnlineResponse.Correlation(request)?.Id : null));
        trace.Mark(stage, detail, request, target);
        return trace;
    }

    public ScaleTracePage Search(string workshop, string? machine, string? ticketId,
        DateTimeOffset? fromUtc, DateTimeOffset? toUtc, ScaleTraceDirection? direction, int page)
    {
        ScaleTraceEntry[] rows;
        lock (gate) rows = history?.ToArray() ?? [];
        var matches = rows.Where(row => row.Workshop == workshop &&
                (string.IsNullOrEmpty(machine) || row.Machine == machine) &&
                (string.IsNullOrEmpty(ticketId) || string.Equals(row.TicketId, ticketId, StringComparison.OrdinalIgnoreCase)) &&
                (fromUtc == null || row.AtUtc >= fromUtc) && (toUtc == null || row.AtUtc <= toUtc) &&
                (direction == null || row.Direction == direction))
            .OrderByDescending(row => row.AtUtc).ToArray();
        var count = Math.Max(1, (matches.Length + PageSize - 1) / PageSize);
        var number = Math.Clamp(page, 1, count);
        var tickets = matches.Where(row => row.TicketId != null).Select(row => row.TicketId)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return new(matches.Skip((number - 1) * PageSize).Take(PageSize).ToArray(), matches.Length, tickets, number, count);
    }

    private async Task ConsumeAsync(Capture capture)
    {
        await foreach (var pending in capture.Events.Reader.ReadAllAsync())
        {
            var row = pending.Entry;
            if (pending.Payload != null) row = row with { Json = Sanitize(pending.Payload) };
            lock (gate)
            {
                history ??= new();
                if (history.Count == HistoryLimit) history.Dequeue();
                history.Enqueue(row);
            }
        }
    }

    private static string Sanitize(object payload)
    {
        try
        {
            var token = payload is string text ? JToken.Parse(text) : JToken.FromObject(payload);
            if (token is not JObject obj) return "[Chỉ hiển thị các trường JSON đã cho phép]";
            var textResult = SelectFields(obj, 0).ToString(Formatting.Indented);
            return textResult.Length <= 4096 ? textResult : "[JSON sau khi lọc vượt giới hạn hiển thị]";
        }
        catch (JsonException)
        {
            return "[Không đọc được JSON]";
        }
    }

    private static JObject SelectFields(JObject source, int depth)
    {
        var safe = new JObject();
        if (depth >= 3) return safe;
        foreach (var property in source.Properties())
        {
            if (property.Name is "Data" or "DataError" or "data")
            {
                if (property.Value is JObject child)
                    safe[property.Name] = SelectFields(child, depth + 1);
                else if (property.Value.Type == JTokenType.String)
                {
                    try { safe[property.Name] = SelectFields(JObject.Parse(property.Value.Value<string>()!), depth + 1); }
                    catch (JsonException) { safe[property.Name] = "[Đã ẩn]"; }
                }
            }
            else if (property.Name is "Id" or "MayCan" or "NgayGio" or "Ngay" or "Stated" or "STT" or "SaveStatus"
                or "IsError" or "IsDataAction" or "duplicated" or "TrongLuong" or "TrongLuongNhan" or "TrongLuongTra"
                or "TrongLuongTare" or "TongSoRo" or "TongSoRoCan" or "TongTrongLuong" or "TongTrongLuongCan"
                or "MaLo" or "MaSize" or "MaThanhPham" or "MaLoaiNguyenLieu" or "active" or "Device")
            {
                if (property.Value is JValue && property.Value.ToString().Length <= 150)
                    safe[property.Name] = property.Value.DeepClone();
            }
        }
        return safe;
    }

    internal readonly record struct Pending(ScaleTraceEntry Entry, object? Payload);

    internal sealed class Capture(string workshop, string? machine, ScaleTraceMode mode, int minutes)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly string Workshop = workshop;
        internal readonly string? Machine = machine;
        internal readonly ScaleTraceMode Mode = mode;
        internal readonly DateTimeOffset StartedUtc = DateTimeOffset.UtcNow;
        internal DateTimeOffset EndsUtc => StartedUtc.AddMinutes(minutes);
        internal readonly Channel<Pending> Events = Channel.CreateBounded<Pending>(new BoundedChannelOptions(1024)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        internal Timer? Expiry;
        internal long Dropped;
        internal ScaleTraceStatus GetStatus() => new(Id, Machine, Mode, StartedUtc, EndsUtc, Interlocked.Read(ref Dropped));
    }
}

public sealed class HqTicketTrace
{
    private readonly ScaleTraceJournal.Capture capture;
    private readonly string machine;
    private readonly string route;
    private readonly string? connection;
    private readonly string? ticketId;
    private readonly Guid attempt = Guid.NewGuid();
    private readonly long started = Stopwatch.GetTimestamp();

    internal HqTicketTrace(ScaleTraceJournal.Capture capture, string machine, string route, string? connection, string? ticketId)
    {
        this.capture = capture;
        this.machine = machine;
        this.route = route.Length <= 160 ? route : route[..160];
        this.connection = connection;
        this.ticketId = ticketId is { Length: <= 100 } ? ticketId : null;
    }

    internal static HqTicketTrace? ForTicket(string machine, string ticketId)
    {
        var trace = HqFirmwareSend.Current?.TicketTrace;
        return trace != null && machine == trace.machine && trace.ticketId == ticketId ? trace : null;
    }

    public bool CapturesJson => capture.Mode == ScaleTraceMode.Json;

    public void Mark(string stage, string? detail = null, object? payload = null, string? target = null)
    {
        var at = DateTimeOffset.UtcNow;
        if (at >= capture.EndsUtc) return;
        var entry = new ScaleTraceEntry(at, capture.Workshop, machine, route, connection, attempt, ticketId,
            stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds, detail, null, target);
        if (capture.Mode != ScaleTraceMode.Json || payload is string { Length: > 8192 }) payload = null;
        if (!capture.Events.Writer.TryWrite(new(entry, payload))) Interlocked.Increment(ref capture.Dropped);
    }
}
