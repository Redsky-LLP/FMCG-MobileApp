// NEW: customers on the route with no order on the given CLOSED date, in stop order.
using MediatR;
using Microsoft.EntityFrameworkCore;
using FMCG.Distribution.Application.Common;
using FMCG.Distribution.Application.Common.Interfaces;

namespace FMCG.Distribution.Application.Features.Orders.Queries;

public class GetLateOrderCustomersQueryHandler(IApplicationDbContext context)
    : IRequestHandler<GetLateOrderCustomersQuery, Result<List<LateOrderCustomerDto>>>
{
    public async Task<Result<List<LateOrderCustomerDto>>> Handle(
        GetLateOrderCustomersQuery request,
        CancellationToken cancellationToken)
    {
        var date = request.Date.Date;

        var isClosed = await context.DailyClosures
            .AnyAsync(c => !c.IsDeleted && c.IsActive
                && c.RouteId == request.RouteId
                && c.ClosureDate.Date == date, cancellationToken);

        if (!isClosed)
            return Result<List<LateOrderCustomerDto>>.Failure(
                $"This route isn't closed for {date:dd MMM yyyy}. Add customers only to a closed day.");

        // Customers who already have an order on this route for this date.
        var customerIdsWithOrder = await context.Orders
            .AsNoTracking()
            .Where(o => !o.IsDeleted
                && o.RouteId == request.RouteId
                && o.OrderDate.Date == date)
            .Select(o => o.CustomerId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var customers = await context.Customers
            .AsNoTracking()
            .Where(c => c.RouteId == request.RouteId
                && c.IsActive
                && !c.IsDeleted
                && !customerIdsWithOrder.Contains(c.Id))
            .OrderBy(c => c.SequenceOrder)
            .ThenBy(c => c.NameEnglish)
            .ToListAsync(cancellationToken);

        var customerIds = customers.Select(c => c.Id).ToList();

        // Last order date per customer — helps the admin confirm the right shop.
        var lastOrderDates = await context.Orders
            .AsNoTracking()
            .Where(o => !o.IsDeleted && customerIds.Contains(o.CustomerId))
            .GroupBy(o => o.CustomerId)
            .Select(g => new { CustomerId = g.Key, Last = g.Max(o => o.OrderDate) })
            .ToDictionaryAsync(x => x.CustomerId, x => x.Last, cancellationToken);

        var result = customers.Select(c => new LateOrderCustomerDto
        {
            CustomerId = c.Id,
            CustomerName = c.NameEnglish,
            CustomerNameMalayalam = c.NameMalayalam,
            PhoneNumber = c.PhoneNumber,
            Address = c.Address,
            SequenceOrder = c.SequenceOrder,
            LastOrderDate = lastOrderDates.TryGetValue(c.Id, out var last) ? last : null,
        }).ToList();

        return Result<List<LateOrderCustomerDto>>.Success(result);
    }
}