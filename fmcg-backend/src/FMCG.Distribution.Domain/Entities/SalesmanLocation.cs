// NEW: one GPS point sent by the salesman's phone during a route run (live tracking).
using FMCG.Distribution.Domain.Common;

namespace FMCG.Distribution.Domain.Entities;

public class SalesmanLocation : BaseEntity
{
    public Guid SalesmanId { get; set; }
    public Guid RouteId { get; set; }
    public Guid RouteExecutionId { get; set; }

    // Null when the phone reported "location off".
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? Accuracy { get; set; }      // metres

    // When the phone took the reading (UTC).
    public DateTime RecordedAt { get; set; }

    // True = the app was open but GPS was off / permission denied.
    public bool LocationOff { get; set; }
}