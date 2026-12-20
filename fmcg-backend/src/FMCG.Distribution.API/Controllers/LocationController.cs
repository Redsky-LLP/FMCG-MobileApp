// NEW: live salesman location tracking.
//   POST /api/v1/location/ping   — salesman's phone sends GPS points (only saved
//                                  while he has a route run in progress)
//   GET  /api/v1/location/day    — admin: route runs for a date + last position
//   GET  /api/v1/location/track  — admin: one run's path + where orders were taken

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using FMCG.Distribution.Application.Common;
using FMCG.Distribution.Application.Common.Interfaces;
using FMCG.Distribution.Domain.Entities;
using FMCG.Distribution.Domain.Enums;
using System.Security.Claims;

namespace FMCG.Distribution.API.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
public class LocationController(IApplicationDbContext context) : ControllerBase
{
    private Guid GetCurrentUserId()
    {
        var claim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(claim, out var id) ? id : Guid.Empty;
    }

    // India is fixed UTC+5:30 — a calendar day in IST as a UTC range.
    private static (DateTime start, DateTime end) IstDayToUtc(DateTime date)
    {
        var start = DateTime.SpecifyKind(date.Date.AddHours(-5.5), DateTimeKind.Utc);
        return (start, start.AddDays(1));
    }

    // ── POST /api/v1/location/ping ──
    [HttpPost("ping")]
    [Authorize(Roles = "Salesman")]
    public async Task<ActionResult<Result<LocationPingResponse>>> Ping([FromBody] LocationPingRequest request)
    {
        var salesmanId = GetCurrentUserId();
        if (salesmanId == Guid.Empty)
            return BadRequest(Result<LocationPingResponse>.Failure("User not authenticated."));

        // Tracking only during a route: the salesman's order-taking run in progress.
        var run = await context.RouteExecutions
            .Where(e => !e.IsDeleted && e.SalesmanId == salesmanId
                && e.Status == ExecutionStatus.InProgress
                && e.ExecutionType == ExecutionType.OrderTaking)
            .OrderByDescending(e => e.StartedAt)
            .FirstOrDefaultAsync();

        if (run == null)
            return Ok(Result<LocationPingResponse>.Success(new LocationPingResponse { Tracking = false }));

        var now = DateTime.UtcNow;
        var rows = new List<SalesmanLocation>();

        if (request.LocationOff)
        {
            rows.Add(new SalesmanLocation
            {
                SalesmanId = salesmanId,
                RouteId = run.RouteId,
                RouteExecutionId = run.Id,
                RecordedAt = now,
                LocationOff = true,
            });
        }

        foreach (var p in request.Points.TakeLast(500))
        {
            if (p.Latitude is < -90 or > 90 || p.Longitude is < -180 or > 180) continue;

            var at = p.RecordedAt?.ToUniversalTime() ?? now;
            if (at > now.AddMinutes(5)) at = now;          // phone clock ahead
            if (at < now.AddHours(-24)) continue;           // too old to matter

            rows.Add(new SalesmanLocation
            {
                SalesmanId = salesmanId,
                RouteId = run.RouteId,
                RouteExecutionId = run.Id,
                Latitude = p.Latitude,
                Longitude = p.Longitude,
                Accuracy = p.Accuracy,
                RecordedAt = DateTime.SpecifyKind(at, DateTimeKind.Utc),
            });
        }

        if (rows.Count > 0)
        {
            await context.SalesmanLocations.AddRangeAsync(rows);
            await context.SaveChangesAsync();
        }

        return Ok(Result<LocationPingResponse>.Success(new LocationPingResponse { Tracking = true }));
    }

    // ── GET /api/v1/location/day?date=yyyy-MM-dd ──
    [HttpGet("day")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<ActionResult<Result<List<LocationRunDto>>>> GetDay([FromQuery] DateTime date)
    {
        var (dayStart, dayEnd) = IstDayToUtc(date);
        var istToday = DateTime.UtcNow.AddHours(5.5).Date;

        // Runs with location points that day, plus (for today) every run in progress.
        var runIdsWithPoints = await context.SalesmanLocations
            .Where(l => l.RecordedAt >= dayStart && l.RecordedAt < dayEnd)
            .Select(l => l.RouteExecutionId)
            .Distinct()
            .ToListAsync();

        var includeInProgress = date.Date == istToday;

        var runs = await context.RouteExecutions
            .AsNoTracking()
            .Include(e => e.Route)
            .Include(e => e.Salesman)
            .Include(e => e.Visits)
            .Where(e => !e.IsDeleted
                && e.ExecutionType == ExecutionType.OrderTaking
                && (runIdsWithPoints.Contains(e.Id)
                    || (includeInProgress && e.Status == ExecutionStatus.InProgress)))
            .ToListAsync();

        var runIds = runs.Select(r => r.Id).ToList();

        // That day's points for these runs (a few hundred per run at most).
        var dayRows = await context.SalesmanLocations
            .AsNoTracking()
            .Where(l => runIds.Contains(l.RouteExecutionId) && l.RecordedAt >= dayStart && l.RecordedAt < dayEnd)
            .ToListAsync();

        var result = runs.Select(r =>
        {
            var rowsOfRun = dayRows.Where(l => l.RouteExecutionId == r.Id).OrderByDescending(l => l.RecordedAt).ToList();
            var last = rowsOfRun.FirstOrDefault();
            var fix = rowsOfRun.FirstOrDefault(l => l.Latitude != null);
            return new LocationRunDto
            {
                ExecutionId = r.Id,
                SalesmanId = r.SalesmanId,
                SalesmanName = r.Salesman?.FullName ?? "Salesman",
                RouteId = r.RouteId,
                RouteName = r.Route?.Name ?? "Route",
                InProgress = r.Status == ExecutionStatus.InProgress,
                StartedAt = r.StartedAt,
                CompletedAt = r.CompletedAt,
                OrdersCount = r.Visits?.Count(v => !v.IsDeleted && v.Status == VisitStatus.OrderPlaced) ?? 0,
                LastUpdateAt = last?.RecordedAt,
                LocationOff = last?.LocationOff ?? false,
                LastLatitude = fix?.Latitude,
                LastLongitude = fix?.Longitude,
                LastFixAt = fix?.RecordedAt,
            };
        })
        .OrderByDescending(r => r.InProgress)
        .ThenByDescending(r => r.LastUpdateAt)
        .ToList();

        return Ok(Result<List<LocationRunDto>>.Success(result));
    }

    // ── GET /api/v1/location/track?executionId=&date=yyyy-MM-dd ──
    [HttpGet("track")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<ActionResult<Result<LocationTrackDto>>> GetTrack(
        [FromQuery] Guid executionId,
        [FromQuery] DateTime date)
    {
        var run = await context.RouteExecutions
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == executionId && !e.IsDeleted);
        if (run == null)
            return BadRequest(Result<LocationTrackDto>.Failure("Route run not found."));

        var (dayStart, dayEnd) = IstDayToUtc(date);

        var points = await context.SalesmanLocations
            .AsNoTracking()
            .Where(l => l.RouteExecutionId == executionId && l.Latitude != null
                && l.RecordedAt >= dayStart && l.RecordedAt < dayEnd)
            .OrderBy(l => l.RecordedAt)
            .Select(l => new LocationPointDto
            {
                Latitude = l.Latitude!.Value,
                Longitude = l.Longitude!.Value,
                RecordedAt = l.RecordedAt,
            })
            .ToListAsync();

        // Orders this salesman saved on this route that day, where location was captured.
        var orders = await context.Orders
            .AsNoTracking()
            .Include(o => o.Customer)
            .Include(o => o.Items)
            .Where(o => !o.IsDeleted
                && o.SalesmanId == run.SalesmanId
                && o.RouteId == run.RouteId
                && o.Latitude != null && o.Longitude != null
                && o.CreatedAt >= dayStart && o.CreatedAt < dayEnd)
            .OrderBy(o => o.CreatedAt)
            .ToListAsync();

        var pins = orders.Select(o => new LocationOrderPinDto
        {
            OrderId = o.Id,
            CustomerName = o.Customer?.NameEnglish ?? "Customer",
            TakenAt = o.CreatedAt,
            TotalAmount = o.Items?.Where(i => !i.IsDeleted).Sum(i => i.SellingPrice * i.Quantity) ?? 0,
            Latitude = o.Latitude!.Value,
            Longitude = o.Longitude!.Value,
        }).ToList();

        return Ok(Result<LocationTrackDto>.Success(new LocationTrackDto
        {
            ExecutionId = executionId,
            Points = points,
            Orders = pins,
        }));
    }
}

// ── Request / response models ──
public class LocationPingRequest
{
    public bool LocationOff { get; set; }
    public List<LocationPingPoint> Points { get; set; } = [];
}

public class LocationPingPoint
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public double? Accuracy { get; set; }
    public DateTime? RecordedAt { get; set; }
}

public class LocationPingResponse
{
    public bool Tracking { get; set; }
}

public class LocationRunDto
{
    public Guid ExecutionId { get; set; }
    public Guid SalesmanId { get; set; }
    public string SalesmanName { get; set; } = string.Empty;
    public Guid RouteId { get; set; }
    public string RouteName { get; set; } = string.Empty;
    public bool InProgress { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int OrdersCount { get; set; }
    public DateTime? LastUpdateAt { get; set; }
    public bool LocationOff { get; set; }
    public double? LastLatitude { get; set; }
    public double? LastLongitude { get; set; }
    public DateTime? LastFixAt { get; set; }
}

public class LocationPointDto
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public DateTime RecordedAt { get; set; }
}

public class LocationOrderPinDto
{
    public Guid OrderId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public DateTime TakenAt { get; set; }
    public decimal TotalAmount { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

public class LocationTrackDto
{
    public Guid ExecutionId { get; set; }
    public List<LocationPointDto> Points { get; set; } = [];
    public List<LocationOrderPinDto> Orders { get; set; } = [];
}