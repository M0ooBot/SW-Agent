using System.Globalization;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>A worker stage that has a finite number of permitted starts.</summary>
public sealed record OwnedStageAllowance(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? MemberRef, string Stage, int AllowanceMs, int Starts = 1);

/// <summary>Bridge-priced hang guards for one owned document preflight or act.</summary>
public sealed record OwnedStagePlan(IReadOnlyList<OwnedStageAllowance> Stages)
{
    /// <summary>The largest allowable duration of one stage.</summary>
    public const int CeilingMs = 600_000;

    private const int OverheadMs = 30_000;
    private const int CleanupMultiple = 16;
    // Provisional until the post-R1 native save-set measurements establish a separate multiple.
    private const int SaveSetMultiple = 16;

    /// <summary>The first stage also bounds dispatch before the worker can acknowledge it.</summary>
    [JsonIgnore]
    public int InitialAllowanceMs => Stages[0].AllowanceMs;

    /// <summary>The number of starts the worker has available across all planned stages.</summary>
    [JsonIgnore]
    public long StageStarts => Stages.Sum(stage => (long)stage.Starts);

    /// <summary>The sum of all available starts. The active stage governs the effective deadline.</summary>
    [JsonIgnore]
    public long ComputeMs => Stages.Sum(stage => (long)stage.AllowanceMs * stage.Starts);

    /// <summary>The preflight identity of a save-set selector in request order, before resolving it.</summary>
    public static string TargetRef(int index) => "target:" + (index + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>Prices a member or job-wide stage from the bridge's originating capture observations.</summary>
    public static int Price(IEnumerable<double?> captureCosts, bool measure, bool saveSet)
    {
        if (measure)
            return CeilingMs;

        var total = 0d;
        foreach (var cost in captureCosts)
        {
            if (cost is not { } milliseconds || !double.IsFinite(milliseconds) || milliseconds < 0)
                return CeilingMs;
            total += milliseconds;
        }

        var multiple = saveSet ? SaveSetMultiple : CleanupMultiple;
        return (int)Math.Ceiling(Math.Min(CeilingMs, multiple * total + OverheadMs));
    }

    internal static bool ValidKey(string? member, string? stage) =>
        (member is null || member is { Length: > 0 and <= 128 } && member.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_')) &&
        stage is { Length: > 0 and <= 64 } && stage.All(char.IsAsciiLetterOrDigit);

    internal void Validate()
    {
        Wire.Require(Stages is { Count: > 0 }, "run: invalid owned stage inventory.");
        Wire.Require(Stages[0] is { MemberRef: null, Stage: "setup", Starts: 1 }, "run: an owned stage plan must start with setup.");
        var keys = new HashSet<(string?, string)>();
        var total = 0L;
        foreach (var stage in Stages)
        {
            Wire.Require(stage is not null && ValidKey(stage.MemberRef, stage.Stage) &&
                stage.AllowanceMs is > 0 and <= CeilingMs && stage.Starts > 0,
                "run: invalid owned stage allowance.");
            Wire.Require(keys.Add((stage!.MemberRef, stage.Stage)), "run: duplicate owned stage entry.");
            var allowance = (long)stage.AllowanceMs * stage.Starts;
            Wire.Require(allowance <= long.MaxValue - total, "run: owned stage allowances exceed the supported range.");
            total += allowance;
        }
    }
}
