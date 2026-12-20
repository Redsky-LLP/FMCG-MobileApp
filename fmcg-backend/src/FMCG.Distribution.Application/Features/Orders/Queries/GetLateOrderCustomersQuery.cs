// NEW: "Add customer" picker — route customers with NO order on a closed day.
using MediatR;
using FMCG.Distribution.Application.Common;

namespace FMCG.Distribution.Application.Features.Orders.Queries;

public class GetLateOrderCustomersQuery : IRequest<Result<List<LateOrderCustomerDto>>>
{
    public Guid RouteId { get; set; }
    public DateTime Date { get; set; }
}

public class LateOrderCustomerDto
{
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string? CustomerNameMalayalam { get; set; }
    public string? PhoneNumber { get; set; }
    public string? Address { get; set; }
    public int SequenceOrder { get; set; }
    public DateTime? LastOrderDate { get; set; }
}