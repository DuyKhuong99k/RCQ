using System.Diagnostics;
using Newtonsoft.Json;

namespace Services;

// Temporary diagnostics for the connected test scale. Release builds do not create traces.
internal sealed class HqTicketTrace
{
    private const string TargetMachine = "14789436";
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly string attempt = Guid.NewGuid().ToString("N");
    private readonly string? id;
    private readonly string logId;

    private HqTicketTrace(string request)
    {
        id = HqOnlineResponse.Correlation(request)?.Id;
        logId = JsonConvert.ToString(id ?? "(unknown)", '"', StringEscapeHandling.EscapeNonAscii);
    }

    internal static HqTicketTrace? Start(string? machine, string request)
    {
#if DEBUG
        if (!string.Equals(machine, TargetMachine, StringComparison.Ordinal)) return null;
        var trace = new HqTicketTrace(request);
        trace.Mark("HUB_RX");
        return trace;
#else
        return null;
#endif
    }

    internal static HqTicketTrace? ForTicket(string machine, string ticketId)
    {
        var trace = HqFirmwareSend.Current?.TicketTrace;
        return trace != null && machine == TargetMachine && trace.id == ticketId ? trace : null;
    }

    internal void Mark(string stage, string? detail = null)
    {
        try
        {
            Debug.WriteLine(FormattableString.Invariant(
                $"[HQ TICKET TRACE] At={DateTimeOffset.Now:O}; Machine={TargetMachine}; Id={logId}; Attempt={attempt}; Stage={stage}; ElapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}; {detail}"));
        }
        catch { /* Diagnostics must not affect the ticket or its reply. */ }
    }
}
