using HomeYarp.Application.Services;
using Microsoft.AspNetCore.Mvc;

namespace HomeYarp.WebServer.Controllers;

[ApiController]
[Route("api/runtime")]
public sealed class RuntimeController : ControllerBase
{
    private readonly IRuntimeReloadService _reload;
    private readonly ILogger<RuntimeController> _logger;

    public RuntimeController(IRuntimeReloadService reload, ILogger<RuntimeController> logger)
    {
        _reload = reload;
        _logger = logger;
    }

    /// <summary>
    /// Applies the saved applications + certificates (the in-memory store, loaded from disk at startup) to the live
    /// YARP route table and SNI cert map. It does not re-read the disk: files edited by hand need a restart.
    /// Saves no longer trigger reload automatically — call this after a batch of edits.
    /// </summary>
    [HttpPost("reload")]
    public async Task<ActionResult<RuntimeReloadResponse>> Reload(CancellationToken cancellationToken)
    {
        _logger.LogInformation("API runtime reload requested");
        await _reload.ReloadAsync(progress: null, cancellationToken);
        return Ok(new RuntimeReloadResponse(_reload.LastReloadedAt));
    }

    [HttpGet]
    public ActionResult<RuntimeReloadResponse> Status()
        => Ok(new RuntimeReloadResponse(_reload.LastReloadedAt));
}

public sealed record RuntimeReloadResponse(DateTimeOffset? LastReloadedAt);
