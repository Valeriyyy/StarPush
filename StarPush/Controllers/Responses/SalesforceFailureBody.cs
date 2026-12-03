namespace StarPush.Controllers.Responses;

/// <summary>A refusal from Salesforce, <c>{error, errorDescription, guidance, rawResponse}</c>.</summary>
internal sealed record SalesforceFailureBody(string Error, string ErrorDescription, string? Guidance, string RawResponse);
