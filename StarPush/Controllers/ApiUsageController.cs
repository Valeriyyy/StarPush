using Application.Connections;
using Application.Usage;
using Microsoft.AspNetCore.Mvc;
using StarPush.ViewModels;

namespace StarPush.Controllers;

public class ApiUsageController(IOrgConnectionProvider connections, IApiUsageService usage) : Controller {
    /// <summary>
    /// The left nav's API Usage on its own, for an open page to poll. Built and serialized as the page's is, so the
    /// nav can swap one for the other.
    /// </summary>
    [HttpGet("/api/api-usage")]
    public async Task<IActionResult> Get(CancellationToken cancellationToken) {
        var connection = await connections.GetAsync(cancellationToken).ConfigureAwait(false);
        return Json(ApiUsageView.For(connection?.LastConnectedAt, usage), SveltePage.JsonOptions);
    }
}
