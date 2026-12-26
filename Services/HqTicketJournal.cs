using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Models.Repos.Models;
using Newtonsoft.Json;
using Vars.Hubs;

namespace Services;

/// <summary>One line of App_Data/ticket-journal/yyyyMMdd.jsonl. Lookup evidence only, never a source for INSERT.</summary>
public sealed record HqTicketJournalEntry
{
    [JsonProperty("utc")] public DateTime Utc { get; init; }
    [JsonProperty("event")] public string Event { get; init; } = "";
    [JsonProperty("source")] public string? Source { get; init; }
    [JsonProperty("machine")] public string? Machine { get; init; }
    [JsonProperty("id")] public string? Id { get; init; }
    [JsonProperty("card")] public string? Card { get; init; }
    [JsonProperty("time")] public string? Time { get; init; }
    [JsonProperty("kg")] public decimal? Kg { get; init; }
    [JsonProperty("tare")] public decimal? Tare { get; init; }
    [JsonProperty("lot")] public string? Lot { get; init; }
    [JsonProperty("size")] public string? Size { get; init; }
    [JsonProperty("product")] public string? Product { get; init; }
    [JsonProperty("material")] public string? Material { get; init; }
    [JsonProperty("saveStatus")] public string? SaveStatus { get; init; }
    [JsonProperty("reason")] public string? Reason { get; init; }
    [JsonProperty("otherId")] public string? OtherId { get; init; }
    [JsonProperty("hash")] public string? Hash { get; init; }
    [JsonProperty("json")] public string? Json { get; init; }
}

/// <summary>
/// Durable trace of HQ tickets. Every failure here (full/slow/read-only disk) is only logged:
/// it must never block or change the result of a ticket. FlushAsync hands the line to the OS, so
/// it survives this process dying, not a power loss.
/// </summary>
public sealed class HqTicketJournal
{
    public const string Rx = "RX", ResultEvent = "RESULT", ReplyEvent = "REPLY", RejectEvent = "REJECT",
        Recheck = "RECHECK", SuspectDuplicate = "SUSPECT_DUP";
    public const string Sent = "SENT", Unconfirmed = "UNCONFIRMED", Absent = "ABSENT";
    public const string AlreadySaved = "ALREADY_SAVED", QueueTimeout = "QUEUE_TIMEOUT";
    public const int RetentionDays = 30, Capacity = 8192, MaxJsonBytes = 8192;
    public static readonly TimeSpan RxBudget = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerSettings Json = new()
    { NullValueHandling = NullValueHandling.Ignore, Formatting = Formatting.None, DateTimeZoneHandling = DateTimeZoneHandling.Utc };

    /// <summary>Does nothing until Start is called, so tests and tools never write to the real App_Data.</summary>
    public static HqTicketJournal Shared { get; } = new();

    private sealed record Item(HqTicketJournalEntry Entry, TaskCompletionSource<bool>? Written);
    private sealed class Session(string directory, Func<string, Stream> open)
    {
        public readonly string Directory = directory;
        public readonly Func<string, Stream> Open = open;
        public readonly Channel<Item> Lines = Channel.CreateBounded<Item>(
            new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        public Task Writer = Task.CompletedTask;
        // Set after one RX used up its budget, so a hung disk costs one ticket 200ms, not every ticket.
        public volatile bool Stalled;
    }

    private Session? session;
    private long dropped, lastLog;

    public string? Directory => Volatile.Read(ref session)?.Directory;
    /// <summary>Lines that did not reach the file, because the queue was full or the disk failed.</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    public static DateOnly BusinessDay(DateTime utc) => DateOnly.FromDateTime(utc.AddHours(7));
    public static string FilePath(string directory, DateOnly day) =>
        Path.Combine(directory, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".jsonl");

    public void Start(string directory, Func<string, Stream>? open = null)
    {
        var next = new Session(Path.GetFullPath(directory), open ?? OpenFile);
        if (Interlocked.CompareExchange(ref session, next, null) != null) return;
        next.Writer = Task.Run(() => WriteAsync(next));
    }

    /// <summary>Stops accepting lines and gives the writer a bounded time to finish the queue.</summary>
    public async Task StopAsync()
    {
        var current = Interlocked.Exchange(ref session, null);
        if (current == null) return;
        current.Lines.Writer.TryComplete();
        try { await current.Writer.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { HqFirmwareSend.Log("[HQ JOURNAL] Stop timed out; last lines may be missing"); }
    }

    /// <summary>Records RX before SQL. Returns null when the journal is off.</summary>
    internal async Task<Ticket?> ReceiveAsync(DataLite data, string machine,
        (string? Lot, string? Size, string? Product, string? Material) selected)
    {
        var ticket = Begin(data, machine, selected);
        if (ticket != null) await AppendAsync(ticket.Line(Rx));
        return ticket;
    }

    internal Ticket? Begin(DataLite data, string machine,
        (string? Lot, string? Size, string? Product, string? Material) selected) =>
        Volatile.Read(ref session) == null ? null : new Ticket(this, new HqTicketJournalEntry
        {
            Source = "ONLINE", Machine = machine, Id = data.Id, Card = data.TheId, Time = data.NgayGio,
            Kg = data.TrongLuong, Tare = data.TrongLuongTare, Lot = selected.Lot, Size = selected.Size,
            Product = selected.Product, Material = selected.Material
        });

    /// <summary>A backup ticket was refused. Same Id, content and reason is written once per business day.</summary>
    public void Reject(string source, string? machine, string? id, string reason, string json)
    {
        if (Volatile.Read(ref session) == null) return;
        try
        {
            var bytes = Utf8.GetBytes(json);
            var length = bytes.Length;
            if (length > MaxJsonBytes)
            {
                length = MaxJsonBytes;
                while (length > 0 && (bytes[length] & 0xC0) == 0x80) length--; // never cut inside a character
            }
            Append(new HqTicketJournalEntry
            {
                Utc = DateTime.UtcNow, Event = RejectEvent, Source = source, Machine = machine, Id = id,
                SaveStatus = HqOnlineResponse.NotSaved, Reason = reason,
                Hash = Convert.ToHexString(SHA256.HashData(bytes)), Json = Utf8.GetString(bytes, 0, length)
            });
        }
        catch (Exception ex) { LogLimited("Reject line failed: " + ex.GetType().Name); }
    }

    /// <summary>Queues a line without waiting.</summary>
    public void Append(HqTicketJournalEntry entry) => Enqueue(entry, null);

    /// <summary>Queues a line and waits, at most RxBudget, until it was handed to the OS.</summary>
    public async Task<bool> AppendAsync(HqTicketJournalEntry entry)
    {
        var current = Volatile.Read(ref session);
        if (current == null) return false;
        var written = current.Stalled ? null : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(entry, written) || written == null) return false;
        try { return await written.Task.WaitAsync(RxBudget); }
        catch (TimeoutException)
        {
            // The writer may have finished between the timeout and here; then nothing is stalled.
            current.Stalled = true;
            if (written.Task.IsCompleted) current.Stalled = false;
            LogLimited("Disk slower than 200ms; tickets continue without waiting");
            return false;
        }
    }

    private bool Enqueue(HqTicketJournalEntry entry, TaskCompletionSource<bool>? written)
    {
        var current = Volatile.Read(ref session);
        if (current == null) return false;
        if (current.Lines.Writer.TryWrite(new(entry, written))) return true;
        Drop(1, "Queue full");
        return false;
    }

    private void Drop(int count, string reason)
    {
        Interlocked.Add(ref dropped, count);
        LogLimited(reason);
    }

    private void LogLimited(string reason)
    {
        var last = Interlocked.Read(ref lastLog);
        if (last != 0 && Stopwatch.GetElapsedTime(last) < LogInterval) return;
        if (Interlocked.CompareExchange(ref lastLog, Stopwatch.GetTimestamp(), last) != last) return;
        HqFirmwareSend.Log($"[HQ JOURNAL] {reason}; DroppedTotal={Dropped}; ticket results are not affected");
    }

    // The only writer. Everything already queued is flushed together, so tickets share one flush.
    private async Task WriteAsync(Session current)
    {
        Stream? stream = null;
        DateOnly? day = null;
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var waiting = new List<TaskCompletionSource<bool>>();
        var fresh = new List<string>();
        var reader = current.Lines.Reader;
        while (await reader.WaitToReadAsync())
        {
            var lines = 0;
            var ok = true;
            waiting.Clear();
            fresh.Clear();
            try
            {
                while (lines < 1024 && reader.TryRead(out var item))
                {
                    lines++;
                    if (item.Written != null) waiting.Add(item.Written);
                    var entryDay = BusinessDay(item.Entry.Utc);
                    if (stream == null || day != entryDay)
                    {
                        if (stream != null) { var old = stream; stream = null; await old.DisposeAsync(); }
                        System.IO.Directory.CreateDirectory(current.Directory);
                        var path = FilePath(current.Directory, entryDay);
                        if (day != entryDay)
                        {
                            rejected = await ReadRejectedAsync(path);
                            DeleteExpired(current.Directory, entryDay);
                        }
                        stream = current.Open(path);
                        day = entryDay;
                    }
                    if (item.Entry.Event == RejectEvent)
                    {
                        var key = RejectKey(item.Entry);
                        if (!rejected.Add(key)) continue;
                        fresh.Add(key);
                    }
                    await stream.WriteAsync(Utf8.GetBytes(JsonConvert.SerializeObject(item.Entry, Json) + "\n"));
                }
                if (stream != null) await stream.FlushAsync();
            }
            catch (Exception ex)
            {
                ok = false;
                foreach (var key in fresh) rejected.Remove(key); // not on disk: allow the next resend to be recorded
                Drop(lines, "Write failed: " + ex.GetType().Name);
                if (stream != null)
                {
                    try { await stream.DisposeAsync(); } catch { /* already logged */ }
                    stream = null; // reopen with the next batch
                }
            }
            current.Stalled = false;
            foreach (var waiter in waiting) waiter.TrySetResult(ok);
        }
        if (stream != null) { try { await stream.DisposeAsync(); } catch { /* nothing left to save */ } }
    }

    private static Stream OpenFile(string path)
    {
        // Readers may open the file while it is written; a second writer may not.
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            if (stream.Length > 0)
            {
                // A killed process can leave half a line. Close it so the next line stays readable.
                stream.Seek(-1, SeekOrigin.End);
                var complete = stream.ReadByte() == '\n';
                stream.Seek(0, SeekOrigin.End);
                if (!complete) stream.WriteByte((byte)'\n');
            }
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static string RejectKey(HqTicketJournalEntry entry) => $"{entry.Id}|{entry.Hash}|{entry.Reason}";

    private static async Task<HashSet<string>> ReadRejectedAsync(string path)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await ReadAsync(path, 0, line =>
        {
            if (line.Contains("\"event\":\"REJECT\"", StringComparison.Ordinal) && Parse(line) is { } entry)
                keys.Add(RejectKey(entry));
        });
        return keys;
    }

    private static void DeleteExpired(string directory, DateOnly today)
    {
        try
        {
            foreach (var path in System.IO.Directory.EnumerateFiles(directory, "*.jsonl"))
                if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyyMMdd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day < today.AddDays(-RetentionDays))
                    File.Delete(path);
        }
        catch (Exception ex) { HqFirmwareSend.Log("[HQ JOURNAL] Cleanup failed: " + ex.GetType().Name); }
    }

    public static HqTicketJournalEntry? Parse(string line)
    {
        try { return JsonConvert.DeserializeObject<HqTicketJournalEntry>(line, Json); }
        catch (JsonException) { return null; } // half a line left by a killed process
    }

    /// <summary>Reads complete lines from offset. Returns where the next read must continue.</summary>
    public static async Task<long> ReadAsync(string path, long offset, Action<string> onLine,
        CancellationToken cancellation = default)
    {
        if (!File.Exists(path)) return offset;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length <= offset) return offset;
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        using var partial = new MemoryStream();
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellation)) > 0)
        {
            var from = 0;
            int end;
            while ((end = Array.IndexOf(buffer, (byte)'\n', from, read - from)) >= 0)
            {
                partial.Write(buffer, from, end - from);
                offset += partial.Length + 1;
                if (partial.Length > 0) onLine(Utf8.GetString(partial.GetBuffer(), 0, (int)partial.Length));
                partial.SetLength(0);
                from = end + 1;
            }
            partial.Write(buffer, from, read - from);
        }
        return offset;
    }

    /// <summary>One received online ticket. The first result wins: a late UI/totals error cannot replace SAVED.</summary>
    internal sealed class Ticket(HqTicketJournal journal, HqTicketJournalEntry fields)
    {
        private string? saveStatus;

        internal HqTicketJournalEntry Line(string name, string? status = null, string? reason = null) =>
            fields with { Utc = DateTime.UtcNow, Event = name, SaveStatus = status, Reason = reason };

        public void Result(string status, string? reason = null)
        {
            if (Interlocked.CompareExchange(ref saveStatus, status, null) == null)
                journal.Append(Line(ResultEvent, status, reason));
        }

        public void Reply(string outcome) => journal.Append(Line(ReplyEvent, Volatile.Read(ref saveStatus), outcome));
    }
}
