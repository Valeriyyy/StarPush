namespace StarPush.Controllers.Responses;

/// <summary>
/// An api error body, <c>{error}</c>. The error bodies are typed so the Bootstrap callback can turn them into a
/// notice; each serializes camelCase exactly as the anonymous object it replaced did.
/// </summary>
internal record ErrorBody(string Error);
