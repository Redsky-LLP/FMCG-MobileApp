using MediatR;
using FMCG.Distribution.Application.Common;
using FMCG.Distribution.Application.Features.Orders.DTOs;

namespace FMCG.Distribution.Application.Features.Orders.Commands;

public class CreateOrderCommand : IRequest<Result<OrderDetailDto>>
{
    public Guid SalesmanId { get; set; }
    public Guid CustomerId { get; set; }
    public string? Remarks { get; set; }
    public Guid? ExecutionId { get; set; } // ← ADD THIS
    public DateTime? ExecutionDate { get; set; } // ← ADD THIS
    public List<CreateOrderItemDto> Items { get; set; } = [];

    // NEW: Link to route execution and visit
    //public Guid? ExecutionId { get; set; }

    public Guid? CustomerVisitId { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}