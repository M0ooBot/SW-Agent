using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Safety;

/// <summary>One session allowance (SPEC/11 §8.3): rule ids the user allowed for one agent session.</summary>
/// <param name="Id">The allowance's id, as the tray and <c>sw_status</c> name it.</param>
/// <param name="SessionId">The agent session it covers.</param>
/// <param name="Client">That session's client, for the tray.</param>
/// <param name="RuleIds">The allowed rules, sorted.</param>
/// <param name="GrantedAt">When the user allowed them.</param>
/// <param name="ExpiresAt">When the allowance ends on its own.</param>
/// <param name="GrantedFor">The change or read whose review granted it.</param>
internal sealed record SessionAllowance(string Id, string SessionId, string Client, ImmutableArray<string> RuleIds,
    DateTimeOffset GrantedAt, DateTimeOffset ExpiresAt, string GrantedFor)
{
    /// <summary>The allowance as <c>sw_status.safetyMode.allowances</c> lists it.</summary>
    /// <returns>The object.</returns>
    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["session"] = AgentSession.SessionRef(SessionId),
        ["ruleIds"] = new JsonArray([.. RuleIds.Select(rule => (JsonNode?)JsonValue.Create(rule))]),
        ["grantedAt"] = GrantedAt.ToString("O", CultureInfo.InvariantCulture),
        ["expiresAt"] = ExpiresAt.ToString("O", CultureInfo.InvariantCulture),
        ["grantedFor"] = GrantedFor,
    };
}

/// <summary>
/// The session allowances (SPEC/11 §8.3): when the user ticks <b>Allow these rules for this agent session</b> in the override
/// review, later changes and reads from the same session that raise only allowed rules pass without a question. An allowance
/// lasts <see cref="Lifetime"/>, or until the session ends, the safety mode changes or the bridge restarts (it is held in memory
/// only). It never covers a floor-ask rule, which asks in every mode, nor a tray confirmation (an approval rule), which Ask keeps.
/// Thread-safe.
/// </summary>
/// <param name="time">The clock.</param>
internal sealed class SessionAllowances(TimeProvider time)
{
    /// <summary>How long an allowance lasts at most.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);

    // A bound on what one bridge holds: more allowances than any session needs, so a runaway client cannot grow the list.
    private const int MaxAllowances = 64;

    private readonly Lock _gate = new();
    private readonly List<SessionAllowance> _allowances = [];
    private int _next;

    /// <summary>Raised, on the thread that changed it, after an allowance was granted or ended (the tray menu follows it).</summary>
    public event Action? Changed;

    /// <summary>Whether a session allowance may cover <paramref name="ruleId"/>: a registered rule of a class Ask asks about through the
    /// override review (proof, scope, backup, mode). Never floor-ask, never an approval, never an unregistered id.</summary>
    /// <param name="ruleId">The rule.</param>
    /// <returns>Whether it can be allowed for a session.</returns>
    public static bool CanCover(string ruleId) => SafetyRules.Find(ruleId) is { } rule &&
        rule.Class is SafetyRuleClass.Proof or SafetyRuleClass.Scope or SafetyRuleClass.Backup or SafetyRuleClass.Mode &&
        SafetyPolicy.Decide(rule, SafetyMode.Ask) == SafetyDecision.Ask;

    /// <summary>
    /// Grants an allowance for the rules of <paramref name="ruleIds"/> that an allowance can cover. Returns null when none can.
    /// </summary>
    /// <param name="sessionId">The agent session.</param>
    /// <param name="client">Its client, for the tray.</param>
    /// <param name="ruleIds">The rules the user allowed.</param>
    /// <param name="grantedFor">The change or read whose review granted it.</param>
    /// <returns>The allowance, or null.</returns>
    public SessionAllowance? Grant(string sessionId, string client, IEnumerable<string> ruleIds, string grantedFor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(ruleIds);
        var rules = ruleIds.Where(CanCover).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
        if (rules.IsEmpty)
            return null;
        SessionAllowance allowance;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Prune(now);
            if (_allowances.Count >= MaxAllowances)
                _allowances.RemoveAt(0); // the oldest
            allowance = new(string.Create(CultureInfo.InvariantCulture, $"a{++_next}"), sessionId, client, rules, now, now + Lifetime, grantedFor);
            _allowances.Add(allowance);
        }
        Changed?.Invoke();
        return allowance;
    }

    /// <summary>
    /// The allowances that together cover every rule of <paramref name="ruleIds"/> for the session, or null when one of them is not
    /// covered (or cannot be: a floor-ask or approval rule is never covered). An empty set is never covered.
    /// </summary>
    /// <param name="sessionId">The agent session.</param>
    /// <param name="ruleIds">The rules a change or read raises.</param>
    /// <returns>The covering allowances, or null.</returns>
    public IReadOnlyList<SessionAllowance>? Covering(string sessionId, IReadOnlyCollection<string> ruleIds)
    {
        ArgumentNullException.ThrowIfNull(ruleIds);
        if (ruleIds.Count == 0 || !ruleIds.All(CanCover))
            return null;
        lock (_gate)
        {
            Prune(time.GetUtcNow());
            var held = _allowances.Where(allowance => allowance.SessionId == sessionId).ToArray();
            var covering = new List<SessionAllowance>();
            foreach (var rule in ruleIds)
            {
                if (held.FirstOrDefault(allowance => allowance.RuleIds.Contains(rule)) is not { } match)
                    return null;
                if (!covering.Contains(match))
                    covering.Add(match);
            }
            return covering;
        }
    }

    /// <summary>The allowances in force, oldest first; one session's when <paramref name="sessionId"/> is given.</summary>
    /// <param name="sessionId">The session, or null for all.</param>
    /// <returns>The allowances.</returns>
    public IReadOnlyList<SessionAllowance> Current(string? sessionId = null)
    {
        lock (_gate)
        {
            Prune(time.GetUtcNow());
            return [.. _allowances.Where(allowance => sessionId is null || allowance.SessionId == sessionId)];
        }
    }

    /// <summary>One session's allowances as <c>sw_status.safetyMode.allowances</c> lists them.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>The array.</returns>
    public JsonArray Describe(string sessionId) => new([.. Current(sessionId).Select(allowance => (JsonNode?)allowance.ToJson())]);

    /// <summary>Ends one allowance (the tray's Revoke).</summary>
    /// <param name="id">The allowance.</param>
    /// <returns>Whether it was in force.</returns>
    public bool Revoke(string id) => RemoveWhere(allowance => allowance.Id == id);

    /// <summary>Ends a session's allowances: the session ended.</summary>
    /// <param name="sessionId">The session.</param>
    public void RevokeSession(string sessionId) => RemoveWhere(allowance => allowance.SessionId == sessionId);

    /// <summary>Ends every allowance: the safety mode changed (SPEC/11 §8.3, §5.2 item 5).</summary>
    public void RevokeAll() => RemoveWhere(_ => true);

    private bool RemoveWhere(Predicate<SessionAllowance> match)
    {
        int removed;
        lock (_gate)
            removed = _allowances.RemoveAll(match);
        if (removed > 0)
            Changed?.Invoke();
        return removed > 0;
    }

    private void Prune(DateTimeOffset now) => _allowances.RemoveAll(allowance => allowance.ExpiresAt <= now);
}
