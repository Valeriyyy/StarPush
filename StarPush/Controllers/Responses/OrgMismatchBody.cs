namespace StarPush.Controllers.Responses;

/// <summary>Credentials that reached a different org than the stored one, <c>{error, storedOrgId, discoveredOrgId}</c>.</summary>
internal sealed record OrgMismatchBody(string Error, string StoredOrgId, string DiscoveredOrgId);
