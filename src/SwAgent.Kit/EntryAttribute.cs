namespace SwAgent;

/// <summary>Identifies the SW-Macro-Database entry implemented by a Kit method.</summary>
/// <param name="id">The exact entry ID from the database manifest.</param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class EntryAttribute(string id) : Attribute
{
    /// <summary>The database manifest entry ID.</summary>
    public string Id { get; } = id;
}
