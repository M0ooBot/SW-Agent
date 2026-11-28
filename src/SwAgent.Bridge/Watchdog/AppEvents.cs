using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace SwAgent.Bridge.Watchdog;

/// <summary>
/// A report Windows Error Reporting wrote to the Application log about a SolidWorks process (issue #12): event 1000
/// (Application Error: an exception SolidWorks did not handle; it can survive it, as on 2026-11-26, when COM absorbed an
/// access violation in <c>slduiu.dll</c> and SolidWorks kept running damaged) or event 1002 (Application Hang: Windows
/// found it not responding and it was closed or ended). Windows logs 1002 only once the hung process has been ended, by
/// when the watchdog usually watches it no longer (it reads the log only for the SolidWorks it watches, which includes
/// the one recovery waits for), so 1002 is rarely seen; the hang windows of <see cref="HealthHistory"/> are what reports
/// a hang that SolidWorks lives through.
/// </summary>
/// <param name="RecordId">The event's record id in the log (unique in it).</param>
/// <param name="EventId">1000 or 1002.</param>
/// <param name="At">When it was logged.</param>
/// <param name="Pid">The SolidWorks process it is about.</param>
/// <param name="ProcessStart">That process's start time, when the event carries it.</param>
/// <param name="Module">The faulting module (event 1000), or null.</param>
/// <param name="ExceptionCode">The exception code as logged, such as <c>c0000005</c> (event 1000), or null.</param>
internal sealed record AppEvent(long RecordId, int EventId, DateTimeOffset At, int Pid, DateTimeOffset? ProcessStart, string? Module, string? ExceptionCode)
{
    /// <summary>Application Error: an unhandled exception.</summary>
    public const int ApplicationError = 1000;

    /// <summary>Application Hang: the process stopped responding and was closed or ended.</summary>
    public const int ApplicationHang = 1002;

    // A FILETIME logged by Windows Error Reporting against a start time read with GetProcessTimes: the same instant, but
    // allow for rounding on either side.
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Whether it is about this process (its id, and its start time when the event carries one).</summary>
    /// <param name="pid">The process id.</param>
    /// <param name="start">Its start time.</param>
    /// <returns>True when it is.</returns>
    public bool Of(int pid, DateTimeOffset start) =>
        Pid == pid && (ProcessStart is not { } created || (created - start).Duration() <= StartTolerance);
}

/// <summary>
/// The Application-log reports about SolidWorks (<see cref="AppEvent"/>), read through the Windows event log API: Win32,
/// never COM, and nothing sent to SolidWorks. Tests give recorded events instead.
/// </summary>
internal interface IAppEventSource
{
    /// <summary>The SolidWorks crash (1000) and hang (1002) reports logged at or after a time, past a record, oldest first.</summary>
    /// <param name="since">The earliest time.</param>
    /// <param name="afterRecord">Only records with a higher id (the log numbers its records in order); 0 for all.</param>
    /// <returns>The reports, at most <see cref="AppEvents.MaxEvents"/>.</returns>
    IReadOnlyList<AppEvent> SolidWorksEvents(DateTimeOffset since, long afterRecord);

    /// <summary>
    /// The newest record's number in the log, whoever wrote it (one record read backwards, no scan), so a cleared log is
    /// noticed. Never throws: null when it cannot tell, or the log is empty.
    /// </summary>
    /// <returns>The number, or null.</returns>
    long? NewestRecord();
}

/// <summary>The real <see cref="IAppEventSource"/>: the local Application log.</summary>
internal sealed class WindowsAppEventSource : IAppEventSource
{
    /// <inheritdoc/>
    public IReadOnlyList<AppEvent> SolidWorksEvents(DateTimeOffset since, long afterRecord)
    {
        using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, AppEvents.Query(since, afterRecord)));
        var found = new List<AppEvent>();
        for (var read = 0; read < AppEvents.MaxEvents; read++)
        {
            using var record = reader.ReadEvent();
            if (record is null)
                break;
            if (AppEvents.Parse(record.ToXml()) is { } report)
                found.Add(report);
        }
        return found;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Record numbers have gaps, so GetLogInformation's oldest number and count do not give the newest (on this machine,
    /// 2026-11-28: oldest 771183 + 13343 records - 1 = 784525, while the newest was 785197; its oldest did not match the
    /// real oldest either). The newest record is read instead.
    /// </remarks>
    public long? NewestRecord()
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, "*") { ReverseDirection = true });
            using var newest = reader.ReadEvent();
            return newest?.RecordId;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null; // the reports are still read, with the record filter as it was
        }
    }
}

/// <summary>The query and the parsing of <see cref="AppEvent"/>s, apart from the log so tests can give recorded XML.</summary>
internal static class AppEvents
{
    /// <summary>The most events one read returns (the query is bounded by time too, so this only caps a burst).</summary>
    public const int MaxEvents = 200;

    /// <summary>The SolidWorks executable's name, as Windows Error Reporting logs it.</summary>
    public const string SolidWorksImage = "SLDWORKS.exe";

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/win/2004/08/events/event";

    /// <summary>
    /// The event log XPath for SolidWorks crash and hang reports logged at or after a time. The application name is
    /// matched in the query (event 1000 names its data, event 1002 does not), so another program crashing in a loop cannot
    /// fill <see cref="MaxEvents"/> ahead of SolidWorks' reports.
    /// </summary>
    /// <param name="since">The earliest time.</param>
    /// <param name="afterRecord">Only records with a higher id; 0 for all. The reads after the first ask only for what is new.</param>
    /// <returns>The query.</returns>
    public static string Query(DateTimeOffset since, long afterRecord = 0) => string.Create(CultureInfo.InvariantCulture,
        $"*[System[((Provider[@Name='Application Error'] and EventID={AppEvent.ApplicationError}) or (Provider[@Name='Application Hang'] and EventID={AppEvent.ApplicationHang})) and TimeCreated[@SystemTime>='{since.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fff}Z']{(afterRecord > 0 ? $" and EventRecordID>{afterRecord}" : "")}] and EventData[Data[@Name='AppName']='{SolidWorksImage}' or Data='{SolidWorksImage}']]");

    /// <summary>
    /// Reads one event's XML (<c>EventRecord.ToXml</c>). Event 1000 names its data (checked against this machine's
    /// SolidWorks 2024 and 2026 reports, 2026-11-15 and 2026-11-25); event 1002's data is read by position (AppName,
    /// AppVersion, ProcessId, StartTime, ...), as Windows 10 and 11 log it, and is not yet checked against a real
    /// SolidWorks hang report.
    /// </summary>
    /// <param name="xml">The event.</param>
    /// <returns>The report, or null when it is not a SolidWorks crash or hang report or cannot be read.</returns>
    public static AppEvent? Parse(string xml)
    {
        XElement? root;
        try
        {
            root = XDocument.Parse(xml).Root;
        }
        catch (XmlException)
        {
            return null;
        }
        var system = root?.Element(Ns + "System");
        if (root is null || system is null
            || !int.TryParse(system.Element(Ns + "EventID")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || !long.TryParse(system.Element(Ns + "EventRecordID")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var record)
            || !DateTimeOffset.TryParse((string?)system.Element(Ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            return null;
        var provider = (string?)system.Element(Ns + "Provider")?.Attribute("Name");
        var data = root.Element(Ns + "EventData")?.Elements(Ns + "Data").ToList() ?? [];
        string? Field(string name, int position) =>
            data.FirstOrDefault(d => (string?)d.Attribute("Name") == name)?.Value
            ?? (data.All(d => d.Attribute("Name") is null) && position < data.Count ? data[position].Value : null);

        var (pidField, startField) = (id, provider) switch
        {
            (AppEvent.ApplicationError, "Application Error") => (Field("ProcessId", 8), Field("ProcessCreationTime", 9)),
            (AppEvent.ApplicationHang, "Application Hang") => (Field("ProcessId", 2), Field("StartTime", 3)),
            _ => (null, null),
        };
        if (!string.Equals(Field("AppName", 0), SolidWorksImage, StringComparison.OrdinalIgnoreCase) || Hex(pidField) is not { } pid || pid is <= 0 or > int.MaxValue)
            return null;
        var start = Hex(startField) is { } fileTime and > 0 ? DateTimeOffset.FromFileTime(fileTime).ToUniversalTime() : (DateTimeOffset?)null;
        return id == AppEvent.ApplicationError
            ? new AppEvent(record, id, at.ToUniversalTime(), (int)pid, start, Blank(Field("ModuleName", 3)), Blank(Field("ExceptionCode", 6)))
            : new AppEvent(record, id, at.ToUniversalTime(), (int)pid, start, null, null);
    }

    // "0x48d4" or "48d4".
    private static long? Hex(string? value)
    {
        var digits = value?.Trim();
        if (digits is null)
            return null;
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            digits = digits[2..];
        return long.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
