using AppModels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Services;

namespace PMSHub.Controllers;

[ApiController]
public sealed class CatalogRefreshController(CatalogSignalQueue queue, IOptions<HubCatalogSignalOptions> options) : ControllerBase
{
    [HttpPost(CatalogChangeSignal.Path)]
    public IActionResult Changed([FromQuery] CatalogArea area)
    {
        var key = options.Value.SharedKey;
        if (!CatalogChangeSignal.ValidKey(key)) return NotFound();
        if (!CatalogChangeSignal.ValidArea(area)) return BadRequest();
        if (!CatalogChangeSignal.Verify(key, area, Request.Headers[CatalogChangeSignal.TimestampHeader].ToString(),
                Request.Headers[CatalogChangeSignal.SignatureHeader].ToString(), DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            return Unauthorized();
        queue.Add(area);
        return Accepted();
    }
}
