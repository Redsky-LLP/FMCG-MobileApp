// NEW: admin "Add customer" on a CLOSED route day — adds an order without reopening the route.
using MediatR;
using FMCG.Distribution.Application.Common;
using FMCG.Distribution.Application.Features.Orders.DTOs;

namespace FMCG.Distribution.Application.Features.Orders.Commands;

public class CreateLateOrderCommand : IRequest<Result<OrderDetailDto>>
{
    public Guid RouteId { get; set; }
    public DateTime ClosureDate { get; set; }
    public Guid CustomerId { get; set; }
    public string? Remarks { get; set; }
    public List<CreateOrderItemDto> Items { get; set; } = [];

    // Set by the controller from the logged-in admin — never from the body.
    public Guid AdminUserId { get; set; }
}