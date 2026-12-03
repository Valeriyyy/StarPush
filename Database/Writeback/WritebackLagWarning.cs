namespace Database.Writeback;

/// <param name="Summary">A few words for the worker card, e.g. "1.2 GB behind the Target Database".</param>
/// <param name="Why">A sentence on what is wrong and what it risks.</param>
/// <param name="Fix">What the user can do about it.</param>
public sealed record WritebackLagWarning(string Summary, string Why, string Fix);
