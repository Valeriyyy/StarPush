namespace Database.Writeback;

/// <summary>
/// How far Writeback is behind the Target Database, as its engine measures it, and whether that needs a look.
/// </summary>
/// <remarks>
/// What is worth a warning differs per engine. Postgres keeps every unconfirmed change for us, so the risk is a
/// full disk and it is measured in bytes. MySQL keeps nothing for us and deletes old binary logs on a timer, so
/// the risk is losing the Writeback Position and it is measured in time.
/// </remarks>
public sealed record WritebackLag {
    /// <summary>Bytes of changes the database holds that Writeback has not confirmed, where the engine knows.</summary>
    public long? Bytes { get; init; }

    /// <summary>How old the oldest change Writeback has not confirmed is, where the engine knows.</summary>
    public TimeSpan? Age { get; init; }

    /// <summary>Null when the lag is nothing to worry about.</summary>
    public WritebackLagWarning? Warning { get; init; }
}

/// <param name="Summary">A few words for the worker card, e.g. "1.2 GB behind the Target Database".</param>
/// <param name="Why">A sentence on what is wrong and what it risks.</param>
/// <param name="Fix">What the user can do about it.</param>
public sealed record WritebackLagWarning(string Summary, string Why, string Fix);
