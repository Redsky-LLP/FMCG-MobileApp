// NEW: creates a late order on a CLOSED route day, without reopening the route:
//  • dated to the closed day (counts in that day's totals / reports / bags)
//  • saved straight away as Closed + Locked
//  • attached to the customer's stop in the closed order-taking run
//  • flagged AddedAfterClosure; the closure's saved totals are recalculated
// Nothing else on the route is unlocked or changed.
using MediatR;
using Microsoft.EntityFrameworkCore;
using FMCG.Distribution.Application.Common;
using FMCG.Distribution.Application.Common.Interfaces;
using FMCG.Distribution.Application.Features.Orders.DTOs;
using FMCG.Distribution.Domain.Entities;
using FMCG.Distribution.Domain.Enums;

namespace FMCG.Distribution.Application.Features.Orders.Commands;

public class CreateLateOrderCommandHandler(IApplicationDbContext context, ISettlementService settlementService)
    : IRequestHandler<CreateLateOrderCommand, Result<OrderDetailDto>>
{
    // Admin vs Salesman bag share — pending client decision.
    // Set to false to credit late orders to the salesman instead.
    //private const bool LateOrdersCountAsAdmin = true;

    public async Task<Result<OrderDetailDto>> Handle(CreateLateOrderCommand request, CancellationToken cancellationToken)
    {
        var date = request.ClosureDate.Date;

        // ── 1. Route must be closed for this date ──
        var closure = await context.DailyClosures
            .FirstOrDefaultAsync(c => !c.IsDeleted && c.IsActive
                && c.RouteId == request.RouteId
                && c.ClosureDate.Date == date, cancellationToken);

        if (closure == null)
            return Result<OrderDetailDto>.Failure(
                $"This route isn't closed for {date:dd MMM yyyy}. Take the order normally instead.");

        var route = await context.Routes
            .FirstOrDefaultAsync(r => r.Id == request.RouteId && !r.IsDeleted, cancellationToken);
        if (route == null)
            return Result<OrderDetailDto>.Failure("Route not found.");

        // ── 2. Customer must belong to this route ──
        var customer = await context.Customers
            .FirstOrDefaultAsync(c => c.Id == request.CustomerId && !c.IsDeleted, cancellationToken);
        if (customer == null)
            return Result<OrderDetailDto>.Failure("Customer not found.");
        if (customer.RouteId != request.RouteId)
            return Result<OrderDetailDto>.Failure($"{customer.NameEnglish} isn't on the {route.Name} route.");

        // ── 3. One order per customer per day ──
        var alreadyHasOrder = await context.Orders
            .AnyAsync(o => !o.IsDeleted
                && o.CustomerId == request.CustomerId
                && o.RouteId == request.RouteId
                && o.OrderDate.Date == date, cancellationToken);
        if (alreadyHasOrder)
            return Result<OrderDetailDto>.Failure(
                $"{customer.NameEnglish} already has an order on {date:dd MMM yyyy}. Use Edit on that order instead.");

        // ── 4. Build items (same rules as a normal order) ──
        if (request.Items.Count == 0 && string.IsNullOrWhiteSpace(request.Remarks))
            return Result<OrderDetailDto>.Failure("Add at least one product or retail remark to create an order.");

        var productIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
        var unitIds = request.Items.Select(i => i.UnitId).Distinct().ToList();

        var productsById = await context.Products
            .Include(p => p.SizeGroup)
            .Where(p => productIds.Contains(p.Id) && !p.IsDeleted)
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        var unitsById = await context.ProductUnits
            .Where(u => unitIds.Contains(u.Id) && !u.IsDeleted)
            .ToDictionaryAsync(u => u.Id, cancellationToken);

        var orderItems = new List<OrderItem>();
        var itemDtos = new List<OrderItemDto>();
        var outOfRange = new List<string>();

        foreach (var item in request.Items)
        {
            // No out-of-stock check: this records a sale that already happened.
            if (!productsById.TryGetValue(item.ProductId, out var product))
                return Result<OrderDetailDto>.Failure($"Product '{item.ProductId}' not found.");

            var qty = ResolveQuantity(item.Quantity, item.QuantityBags, item.QuantityBoxes, item.QuantityTins);
            if (qty <= 0)
                return Result<OrderDetailDto>.Failure($"Quantity must be greater than zero for '{product.NameEnglish}'.");
            if (item.SellingPrice <= 0)
                return Result<OrderDetailDto>.Failure($"Selling price must be greater than zero for '{product.NameEnglish}'.");
            if (!unitsById.TryGetValue(item.UnitId, out var unit))
                return Result<OrderDetailDto>.Failure($"Unit not found for product '{product.NameEnglish}'.");

            // Same ±10% rule as route closure — order is locked immediately, so price must be right.
            if (product.BasePrice > 0
                && (item.SellingPrice < product.BasePrice * 0.9m || item.SellingPrice > product.BasePrice * 1.1m))
                outOfRange.Add(product.NameEnglish);

            orderItems.Add(new OrderItem
            {
                Id = Guid.NewGuid(),
                ProductId = item.ProductId,
                Quantity = qty,
                UnitId = item.UnitId,
                SellingPrice = item.SellingPrice,
                BasePriceAtTime = product.BasePrice,
                ProductNameAtTime = product.NameEnglish,
                ProductNameMalayalamAtTime = product.NameMalayalam,
                SizeGroupNameAtTime = product.SizeGroup?.Name,
                QuantityBags = item.QuantityBags,
                QuantityBoxes = item.QuantityBoxes,
                QuantityTins = item.QuantityTins,
            });

            itemDtos.Add(new OrderItemDto
            {
                Id = Guid.NewGuid(),
                ProductId = product.Id,
                ProductName = product.NameEnglish,
                ProductNameMalayalam = product.NameMalayalam,
                Quantity = qty,
                UnitId = unit.Id,
                UnitName = unit.Name,
                UnitSymbol = unit.Symbol,
                SellingPrice = item.SellingPrice,
                BasePriceAtTime = product.BasePrice,
                QuantityBags = item.QuantityBags,
                QuantityBoxes = item.QuantityBoxes,
                QuantityTins = item.QuantityTins,
            });
        }

        if (outOfRange.Count > 0)
            return Result<OrderDetailDto>.Failure(
                $"Price is outside ±10% of base price for: {string.Join(", ", outOfRange)}. Fix the price and save again.");

        // ── 5. The order-taking run of that closed day ──
        // The latest order-taking run of this route completed up to the closure —
        // the same run Reopen would reopen. (The salesman may have completed it
        // himself hours before admin closed the route.)
        var latestAllowed = closure.ClosedAt.AddMinutes(10);
        var execution = await context.RouteExecutions
            .Where(e => !e.IsDeleted
                && e.RouteId == request.RouteId
                && e.ExecutionType == ExecutionType.OrderTaking
                && e.Status == ExecutionStatus.Completed
                && e.CompletedAt != null
                && e.CompletedAt <= latestAllowed)
            .OrderByDescending(e => e.CompletedAt)
            .FirstOrDefaultAsync(cancellationToken);

        // ── 6. Which salesman the order belongs to ──
        var salesmanId = execution?.SalesmanId
            ?? route.AssignedSalesmanId
            ?? await context.Orders
                .Where(o => !o.IsDeleted && o.RouteId == request.RouteId && o.OrderDate.Date == date)
                .GroupBy(o => o.SalesmanId)
                .OrderByDescending(g => g.Count())
                .Select(g => (Guid?)g.Key)
                .FirstOrDefaultAsync(cancellationToken);

        if (salesmanId == null)
            return Result<OrderDetailDto>.Failure(
                $"Couldn't find the salesman for {route.Name} on {date:dd MMM yyyy}.");

        var adminId = request.AdminUserId.ToString();
        var now = DateTime.UtcNow;

        // ── 7. Make sure the customer has a stop in the closed run ──
        CustomerVisit? visit = null;
        if (execution != null)
        {
            visit = await context.CustomerVisits
                .FirstOrDefaultAsync(v => v.RouteExecutionId == execution.Id
                    && v.CustomerId == request.CustomerId && !v.IsDeleted, cancellationToken);

            if (visit != null && visit.OrderId.HasValue)
                return Result<OrderDetailDto>.Failure(
                    $"{customer.NameEnglish} already has an order on this run. Use Edit on that order instead.");

            if (visit == null)
            {
                // Customer wasn't in that day's run (e.g. added to the route later).
                var maxSeq = await context.CustomerVisits
                    .Where(v => v.RouteExecutionId == execution.Id && !v.IsDeleted)
                    .Select(v => (int?)v.SequenceOrder)
                    .MaxAsync(cancellationToken) ?? 0;

                visit = new CustomerVisit
                {
                    Id = Guid.NewGuid(),
                    RouteExecutionId = execution.Id,
                    CustomerId = request.CustomerId,
                    SequenceOrder = maxSeq + 1,
                    Status = VisitStatus.Pending,
                    CreatedBy = adminId,
                };
                await context.CustomerVisits.AddAsync(visit, cancellationToken);
                // Saved before the order: Order and CustomerVisit reference each other.
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        // ── 8. Create the order — already Closed + Locked ──
        var order = new Order
        {
            Id = Guid.NewGuid(),
            OrderNumber = await GenerateOrderNumberAsync(cancellationToken),
            CustomerId = request.CustomerId,
            RouteId = request.RouteId,
            SalesmanId = salesmanId.Value,
            OrderDate = closure.ClosureDate.Date,
            ExecutionId = execution?.Id,
            ExecutionDate = execution?.ExecutionDate,
            CustomerVisitId = visit?.Id,
            Status = OrderStatus.Closed,
            IsLocked = true,
            ClosedAt = now,
            ClosedByRouteClosure = true,
            AddedAfterClosure = true,
            TakenByAdmin = customer.OrderTakenByAdmin,   // same rule as a normal order: follows who the customer is assigned to
            Remarks = request.Remarks,
            Items = orderItems,
            CreatedBy = adminId,
        };

        await context.Orders.AddAsync(order, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);

        // ── 9. Mark the stop as ordered ──
        if (visit != null)
        {
            visit.Status = VisitStatus.OrderPlaced;
            visit.OrderId = order.Id;
            visit.VisitedAt = now;
            visit.UpdateTimestamp(adminId);
        }

        // ── 10. Refresh the closure's saved totals to include this order ──
        var summary = await settlementService.CalculateExpectedCashAsync(request.RouteId, closure.ClosureDate, cancellationToken);
        closure.TotalSales = summary.TotalSales;
        closure.TotalOutstanding = summary.TotalOutstanding;
        closure.ExpectedCash = summary.ExpectedCash;
        closure.UpdateTimestamp(adminId);

        await context.SaveChangesAsync(cancellationToken);

        return Result<OrderDetailDto>.Success(new OrderDetailDto
        {
            Id = order.Id,
            OrderNumber = order.OrderNumber,
            CustomerId = order.CustomerId,
            CustomerName = customer.NameEnglish,
            CustomerNameMalayalam = customer.NameMalayalam,
            RouteId = order.RouteId,
            RouteName = route.Name,
            SalesmanId = order.SalesmanId,
            Status = order.Status,
            OrderDate = order.OrderDate,
            TotalItems = itemDtos.Count,
            TotalQuantity = itemDtos.Sum(i => i.Quantity),
            TotalAmount = itemDtos.Sum(i => i.SellingPrice * i.Quantity),
            Remarks = order.Remarks,
            ClosedAt = order.ClosedAt,
            CreatedAt = order.CreatedAt,
            IsLocked = true,
            AddedAfterClosure = true,
            Items = itemDtos,
        }, $"Order added to {date:dd MMM yyyy} for {customer.NameEnglish}.");
    }

    private async Task<string> GenerateOrderNumberAsync(CancellationToken cancellationToken)
    {
        var datePart = DateTime.UtcNow.ToString("yyyyMMdd");
        var seqValue = await context.NextOrderSequenceAsync(cancellationToken);
        return $"ORD-{datePart}-{seqValue:D4}";
    }

    private static decimal ResolveQuantity(decimal rawQty, int? bags, int? boxes, int? tins)
    {
        if (bags.HasValue || boxes.HasValue || tins.HasValue)
            return (bags ?? 0) + (boxes ?? 0) + (tins ?? 0);
        return rawQty;
    }
}