// PATH: src/FMCG.Distribution.Application/Features/Orders/Queries/GetOrderByIdQueryHandler.cs
// FIXED: Use primary constructor
// FIXED: ProductName/ProductNameMalayalam now prefer the ProductNameAtTime/ProductNameMalayalamAtTime
//        snapshot captured at order-creation time, falling back to the live Product row only for
//        older rows that predate this field. This is what powers the "Review Order" popup, and it
//        was previously always live-joining — so renaming a product (even after an order was closed,
//        reopened, and re-closed) would silently change what this popup showed for old orders, even
//        though the Billing Sheet / Loading Sheet already correctly kept the original name frozen.

using MediatR;
using Microsoft.EntityFrameworkCore;
using FMCG.Distribution.Application.Common;
using FMCG.Distribution.Application.Common.Interfaces;
using FMCG.Distribution.Application.Features.Orders.DTOs;

namespace FMCG.Distribution.Application.Features.Orders.Queries;

public class GetOrderByIdQueryHandler(IApplicationDbContext context)
    : IRequestHandler<GetOrderByIdQuery, Result<OrderDetailDto>>
{
    public async Task<Result<OrderDetailDto>> Handle(GetOrderByIdQuery request, CancellationToken cancellationToken)
    {
        var order = await context.Orders
            .AsNoTracking()
            .Include(o => o.Customer)
            .Include(o => o.Route)
            .Include(o => o.Items!)
                .ThenInclude(i => i.Product)
            .Include(o => o.Items!)
                .ThenInclude(i => i.Unit)
            .FirstOrDefaultAsync(o => o.Id == request.Id && !o.IsDeleted, cancellationToken);

        if (order == null)
        {
            return Result<OrderDetailDto>.Failure("Order not found.");
        }

        // Authorization: Salesman can only view their own orders
        if (!request.IsAdmin && request.SalesmanId.HasValue && order.SalesmanId != request.SalesmanId.Value)
        {
            return Result<OrderDetailDto>.Failure("You are not authorized to view this order.");
        }

        var itemDtos = new List<OrderItemDto>();
        foreach (var item in order.Items ?? [])
        {
            // ── PERFORMANCE FIX: Product and Unit were already eagerly loaded by the
            // .Include()/.ThenInclude() calls above in the SAME query — item.Product and
            // item.Unit are already populated in memory. The previous code ignored that
            // and ran two brand-new database round-trips per item instead (one for
            // Products, one for ProductUnits), turning a 7-item order into 15 sequential
            // DB calls instead of 1. Across a cross-cloud connection (app server and DB
            // in different data centers), each of those round-trips costs real time —
            // this was a meaningful chunk of "why does this page feel slow." ──
            var product = item.Product;
            var unit = item.Unit;

            itemDtos.Add(new OrderItemDto
            {
                Id = item.Id,
                ProductId = item.ProductId,
                // ── Snapshot-first: shows what was actually on the order at the time it
                // was placed, not whatever the product happens to be named right now. ──
                ProductName = item.ProductNameAtTime ?? product?.NameEnglish ?? string.Empty,
                ProductNameMalayalam = item.ProductNameMalayalamAtTime ?? product?.NameMalayalam,
                Quantity = item.Quantity,
                UnitId = item.UnitId,
                UnitName = unit?.Name ?? string.Empty,
                UnitSymbol = unit?.Symbol,
                SellingPrice = item.SellingPrice,
                BasePriceAtTime = item.BasePriceAtTime,
                QuantityBags = item.QuantityBags,
                QuantityBoxes = item.QuantityBoxes,
                QuantityTins = item.QuantityTins,
            });
        }

        var resultDto = new OrderDetailDto
        {
            Id = order.Id,
            OrderNumber = order.OrderNumber,
            CustomerId = order.CustomerId,
            CustomerName = order.Customer?.NameEnglish ?? string.Empty,
            CustomerNameMalayalam = order.Customer?.NameMalayalam,
            RouteId = order.RouteId,
            RouteName = order.Route?.Name ?? string.Empty,
            Status = order.Status,
            OrderDate = order.OrderDate,
            TotalItems = itemDtos.Count,
            TotalQuantity = itemDtos.Sum(i => i.Quantity),
            TotalAmount = itemDtos.Sum(i => i.SellingPrice * i.Quantity),
            Remarks = order.Remarks,
            SubmittedAt = order.SubmittedAt,
            ClosedAt = order.ClosedAt,
            CreatedAt = order.CreatedAt,
            Items = itemDtos,
            IsLocked = order.IsLocked,
            AddedAfterClosure = order.AddedAfterClosure,
        };

        return Result<OrderDetailDto>.Success(resultDto);
    }
}