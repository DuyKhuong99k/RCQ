using System.Diagnostics;

namespace Services;

/// <summary>Only log slow HQ requests; no payload, credentials, or per-ticket synchronous disk writes.</summary>
public sealed class HqOnlineTiming(string machine, string id) : IDisposable
{
    private readonly long started = Stopwatch.GetTimestamp();
    public double QueueMs { get; set; }
    public double SqlMs { get; set; }
    public double TotalsMs { get; set; }
    public double IdentityMs { get; set; }
    public string Outcome { get; set; } = "UNCONFIRMED";
    internal HqTicketJournal.Ticket? Journal { get; set; }
    public void Dispose()
    {
        var total = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        HqTicketTrace.ForTicket(machine, id)?.Mark("ROUTE_TIMING", FormattableString.Invariant(
            $"Outcome={Outcome}; QueueMs={QueueMs:F1}; SqlMs={SqlMs:F1}; TotalsMs={TotalsMs:F1}; IdentityMs={IdentityMs:F1}"));
        if (total >= 2000)
            HqFirmwareSend.Log(FormattableString.Invariant($"[HQ ONLINE SLOW] Machine={machine}; Id={id}; Outcome={Outcome}; TotalMs={total:F0}; QueueMs={QueueMs:F0}; SqlMs={SqlMs:F0}; TotalsMs={TotalsMs:F0}; IdentityMs={IdentityMs:F0}"));
    }
}
