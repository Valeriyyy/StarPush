using Application.Connections;
using Application.Pipeline;
using Application.Usage;
using Microsoft.AspNetCore.Mvc;
using StarPush.ViewModels;

namespace StarPush.Controllers.Pages;

public class OrgConnectionPageController(IPipelineStatusService pipeline, IApiUsageService usage,
    IOrgConnectionService connections) : PageController(pipeline, usage) {
    [HttpGet("/org-connection")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken) {
        var connection = await connections.GetAsync(cancellationToken).ConfigureAwait(false);
        var notice = OrgConnectionNotice.Take(TempData);

        return await SveltePageAsync("org-connection", "Org Connection", NavKey.OrgConnection,
            _ => OrgConnectionView.For(connection, notice), cancellationToken).ConfigureAwait(false);
    }
}
