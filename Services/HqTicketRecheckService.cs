using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Models.Repos;
using Models.Repos.Models;
using System.Globalization;

namespace Services;

/// <summary>
/// Reads the ticket journal and settles tickets whose outcome was never recorded. SQL is read only:
/// this service marks lines in the journal, it never inserts, blocks, merges or deletes a ticket.
/// </summary>
public class HqTicketRecheckService(HqTicketJournal journal, ILogger<HqTicketRecheckService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan PendingAge = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(2);
    private const int SqlBatch = 100;

    private readonly Dictionary<string, long> offsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string? Machine, string? Id), HqTicketJournalEntry> pending = new();
    // Recent online tickets by content, to compare a saved-but-unconfirmed ticket with the next ones.
    private readonly Dictionary<(string? Machine, string? Card, decimal? Kg, decimal? Tare), List<Seen>> recent = new();
    private readonly Dictionary<(string? First, string? Second), HqTicketJournalEntry> suspects = new();
    private readonly HashSet<(string? First, string? Second)> marked = new();

    private sealed class Seen(string? id, DateTime savedUtc)
    {
        public readonly string? Id = id;
        public readonly DateTime SavedUtc = savedUtc;
        public DateTime? UnconfirmedUtc;
    }

    // Overridable only for isolated database tests.
    protected virtual dbPMScontext CreateDb() => new();
    protected virtual DateTime UtcNow => DateTime.UtcNow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // reading two days of lines must not delay startup
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError("[HQ JOURNAL RECHECK] {Error}; will retry", ex.GetType().Name);
            }
            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await journal.StopAsync();
    }

    public async Task RunOnceAsync(CancellationToken cancellation)
    {
        if (journal.Directory is not { } directory) return;
        var today = HqTicketJournal.BusinessDay(UtcNow);
        foreach (var day in new[] { today.AddDays(-1), today })
        {
            var path = HqTicketJournal.FilePath(directory, day);
            offsets[path] = await HqTicketJournal.ReadAsync(path, offsets.GetValueOrDefault(path), line =>
            {
                if (HqTicketJournal.Parse(line) is { } entry) Track(entry);
            }, cancellation);
        }
        foreach (var old in offsets.Keys.Where(x => x != HqTicketJournal.FilePath(directory, today) &&
                     x != HqTicketJournal.FilePath(directory, today.AddDays(-1))).ToArray()) offsets.Remove(old);

        await MarkSuspectsAsync();
        await RecheckAsync(cancellation);
        // Everything older than the window can no longer be half of a new pair.
        foreach (var (key, list) in recent.ToArray())
        {
            list.RemoveAll(x => (x.UnconfirmedUtc ?? x.SavedUtc) < UtcNow - DuplicateWindow - PendingAge);
            if (list.Count == 0) recent.Remove(key);
        }
    }

    private void Track(HqTicketJournalEntry entry)
    {
        var key = (entry.Machine, entry.Id);
        switch (entry.Event)
        {
            case HqTicketJournal.Rx:
                pending[key] = entry;
                break;
            case HqTicketJournal.Recheck:
                // A resend recorded while SQL was being read has its own outcome still to come.
                if (pending.TryGetValue(key, out var checkedEntry) && checkedEntry.Utc <= entry.Utc - PendingAge)
                    pending.Remove(key);
                break;
            // A queue timeout says nothing about the earlier attempt still being processed.
            case HqTicketJournal.ResultEvent when entry.Reason != HqTicketJournal.QueueTimeout:
                if (entry.SaveStatus is HqOnlineResponse.Saved or HqOnlineResponse.NotSaved) pending.Remove(key);
                if (entry.SaveStatus == HqOnlineResponse.Saved && entry.Reason != HqTicketJournal.AlreadySaved)
                {
                    var saved = new Seen(entry.Id, entry.Utc);
                    var same = Same(entry);
                    foreach (var other in same) Suspect(other, saved, entry);
                    same.Add(saved);
                }
                break;
            case HqTicketJournal.ReplyEvent when entry.SaveStatus == HqOnlineResponse.Saved:
                if (Same(entry).LastOrDefault(x => x.Id == entry.Id) is { } ticket)
                {
                    var confirmed = entry.Reason == HqTicketJournal.Sent;
                    ticket.UnconfirmedUtc = confirmed ? null : entry.Utc;
                    // The next ticket can be saved before this reply gave up.
                    if (!confirmed)
                        foreach (var other in Same(entry)) Suspect(ticket, other, entry);
                }
                break;
            case HqTicketJournal.SuspectDuplicate:
                marked.Add((entry.Id, entry.OtherId));
                suspects.Remove((entry.Id, entry.OtherId));
                break;
        }
    }

    private List<Seen> Same(HqTicketJournalEntry entry)
    {
        var key = (entry.Machine, entry.Card, entry.Kg, entry.Tare);
        if (!recent.TryGetValue(key, out var list)) recent[key] = list = new();
        return list;
    }

    private void Suspect(Seen first, Seen second, HqTicketJournalEntry fields)
    {
        if (first.UnconfirmedUtc is not { } lost || first.Id == second.Id ||
            second.SavedUtc < first.SavedUtc || second.SavedUtc > lost + DuplicateWindow) return;
        var pair = (first.Id, second.Id);
        if (marked.Contains(pair)) return;
        suspects[pair] = fields with
        {
            Event = HqTicketJournal.SuspectDuplicate, Id = first.Id, OtherId = second.Id,
            Time = null, SaveStatus = null, Reason = "Same machine, card, kg and tare after an unconfirmed reply"
        };
    }

    private async Task MarkSuspectsAsync()
    {
        foreach (var (pair, entry) in suspects.ToArray())
        {
            // Not confirmed on disk within the budget: keep it, the next run reads the file first.
            if (!await journal.AppendAsync(entry with { Utc = UtcNow })) continue;
            suspects.Remove(pair);
            marked.Add(pair);
            logger.LogWarning("[HQ JOURNAL SUSPECT_DUP] Machine={Machine}; Id={First}; OtherId={Second}; both tickets kept",
                entry.Machine, pair.First, pair.Second);
        }
    }

    private async Task RecheckAsync(CancellationToken cancellation)
    {
        var due = pending.Where(x => x.Value.Utc <= UtcNow - PendingAge).Select(x => x.Value).ToArray();
        foreach (var batch in due.Chunk(SqlBatch))
        {
            var ids = batch.Select(x => x.Id!).Distinct().ToList();
            List<HQ_PhieuCan> rows;
            await using (var db = CreateDb())
            {
                db.Database.SetCommandTimeout(15);
                rows = await db.HqPhieuCans.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(cancellation);
            }
            foreach (var entry in batch)
            {
                var row = rows.FirstOrDefault(x => string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
                var saved = row != null && row.MayCan == entry.Machine && row.TheId == entry.Card &&
                    row.TrongLuong == entry.Kg && row.TrongLuongTare == entry.Tare &&
                    row.NgayGio.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) == entry.Time;
                var reason = saved || row == null ? null : "Id belongs to a ticket with other content";
                var written = await journal.AppendAsync(entry with
                {
                    Utc = UtcNow, Event = HqTicketJournal.Recheck, Reason = reason,
                    SaveStatus = saved ? HqOnlineResponse.Saved : HqTicketJournal.Absent
                });
                if (written) pending.Remove((entry.Machine, entry.Id)); // otherwise retried on the next run
                if (!saved)
                    logger.LogWarning("[HQ JOURNAL ABSENT] Machine={Machine}; Id={Id}; Time={Time}; Kg={Kg}; not in HQ_PhieuCan; {Reason}",
                        entry.Machine, entry.Id, entry.Time, entry.Kg, reason);
            }
        }
    }
}
