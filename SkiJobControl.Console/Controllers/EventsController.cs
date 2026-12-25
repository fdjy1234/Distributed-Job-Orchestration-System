using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SkiJobControl.Console.Auth;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Controllers;

[ApiController]
[Authorize(Policies.View)]
[Route("api/events")]
public class EventsController(ISystemEventStore store) : ControllerBase
{
    /// <summary>The newest system events, newest first.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<SystemEventRecord>>> List([FromQuery, Range(1, 1000)] int take = 200, CancellationToken ct = default)
        => Ok(await store.ListAsync(take, ct));
}
