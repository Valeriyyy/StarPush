namespace StarPush.Controllers.Responses;

/// <summary>An App Database failure, <c>{error, detail}</c>.</summary>
internal sealed record DatabaseErrorBody(string Error, string Detail) : ErrorBody(Error);
