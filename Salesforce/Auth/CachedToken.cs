namespace Salesforce.Auth;

internal sealed record CachedToken(AuthToken Token, DateTimeOffset ExpiresAt);
