// PATH: src/FMCG.Distribution.Application/Features/Reports/Queries/GetAdditionalRevenueReportQueryHandler.cs
// CHANGED: report is now split into two sections —
//   1. ADDITIONAL REVENUE  — only items sold ABOVE base price (positive amounts)
//   2. LOSS                — only items sold BELOW base price (negative amounts),
//                            always starting on a NEW PAGE after section 1.
// The split is per ITEM, not per customer: a customer who has both kinds of
// items appears in section 1 with their above-base items and again in
// section 2 with their below-base items. Summary cards at the top now show
// Additional revenue, Loss and Net separately; a net summary closes the report.
// Data query and the revenue formula are unchanged.

using MediatR;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using FMCG.Distribution.Application.Common;
using FMCG.Distribution.Application.Common.Interfaces;
using FMCG.Distribution.Application.Features.Reports.DTOs;
using FMCG.Distribution.Domain.Enums;
using PdfUnit = QuestPDF.Infrastructure.Unit;

namespace FMCG.Distribution.Application.Features.Reports.Queries;

public class GetAdditionalRevenueReportQueryHandler : IRequestHandler<GetAdditionalRevenueReportQuery, Result<byte[]>>
{
    private readonly IApplicationDbContext _context;

    public GetAdditionalRevenueReportQueryHandler(IApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<Result<byte[]>> Handle(GetAdditionalRevenueReportQuery request, CancellationToken cancellationToken)
    {
        var fromDate = request.FromDate ?? DateTime.UtcNow.Date.AddDays(-30);
        var toDate = request.ToDate ?? DateTime.UtcNow.Date;

        Console.WriteLine($"🔵 Additional Revenue Report: {fromDate:yyyy-MM-dd} to {toDate:yyyy-MM-dd}");

        // Closed orders within the date range (report is customer/date based,
        // so it no longer depends on salesmen at all).
        var orders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.Customer)
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
            .Where(o => !o.IsDeleted
                && o.OrderDate.Date >= fromDate.Date
                && o.OrderDate.Date <= toDate.Date
                && o.Status == OrderStatus.Closed)
            .ToListAsync(cancellationToken);

        Console.WriteLine($"🔵 Orders found: {orders.Count}");

        var reportData = new AdditionalRevenueReportDataDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            GeneratedAt = DateTime.UtcNow,
            Items = new List<AdditionalRevenueReportItemDto>(),
            GrandTotalAdditionalRevenue = 0
        };

        // ─── Calculate additional revenue for each order item ───
        foreach (var order in orders)
        {
            foreach (var item in order.Items)
            {
                if (item.ProductId == Guid.Empty) continue;
                if (item.Product == null) continue;

                var product = item.Product;

                // ─── Get Unit Size from Product ───
                var unitSize = product.UnitSize ?? 1;

                // ─── Calculate Additional Revenue ───
                // (Selling Price - Base Price) × Unit Size × Quantity
                var priceDiff = item.SellingPrice - item.BasePriceAtTime;
                var additionalRevenue = priceDiff * unitSize * item.Quantity;

                // ─── Only include if additional revenue is not zero ───
                if (additionalRevenue != 0)
                {
                    reportData.Items.Add(new AdditionalRevenueReportItemDto
                    {
                        CustomerId = order.CustomerId,
                        CustomerName = order.Customer?.NameEnglish ?? "Unknown",
                        OrderDate = order.OrderDate.Date,
                        ProductName = product.NameEnglish,
                        Quantity = item.Quantity,
                        BasePrice = item.BasePriceAtTime,
                        SellingPrice = item.SellingPrice,
                        UnitSize = unitSize,
                        AdditionalRevenue = additionalRevenue
                    });

                    reportData.GrandTotalAdditionalRevenue += additionalRevenue;
                }
            }
        }

        // Sort by customer, then date, then product
        reportData.Items = reportData.Items
            .OrderBy(i => i.CustomerName)
            .ThenBy(i => i.OrderDate)
            .ThenBy(i => i.ProductName)
            .ToList();

        reportData.TotalCustomers = reportData.Items
            .Select(i => i.CustomerId)
            .Distinct()
            .Count();

        Console.WriteLine($"🔵 Total Additional Revenue (net): {reportData.GrandTotalAdditionalRevenue}");

        var pdfBytes = GenerateAdditionalRevenueReportPdf(reportData);
        return Result<byte[]>.Success(pdfBytes);
    }

    private static string Money(decimal v) => $"₹{v:N2}";
    private static string MoneyColor(decimal v) => v >= 0 ? Colors.Green.Medium : Colors.Red.Medium;

    private byte[] GenerateAdditionalRevenueReportPdf(AdditionalRevenueReportDataDto data)
    {
        // ── Split per item: above base price vs below base price ──
        var gainItems = data.Items.Where(i => i.AdditionalRevenue > 0).ToList();
        var lossItems = data.Items.Where(i => i.AdditionalRevenue < 0).ToList();

        var gainTotal = gainItems.Sum(i => i.AdditionalRevenue);
        var lossTotal = lossItems.Sum(i => i.AdditionalRevenue);   // negative number
        var netTotal = gainTotal + lossTotal;                       // == GrandTotalAdditionalRevenue

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(0.5f, PdfUnit.Centimetre);
                page.DefaultTextStyle(x => x.FontSize(7).FontFamily("Arial"));

                // ─── Header ───
                page.Header()
                    .BorderBottom(0.5f)
                    .PaddingBottom(5)
                    .AlignRight()
                    .Column(col =>
                    {
                        col.Item().Text("ADDITIONAL REVENUE REPORT").FontSize(14).Bold();
                        col.Item().Text($"Period: {data.FromDate:dd-MM-yyyy} to {data.ToDate:dd-MM-yyyy}");
                    });

                // ─── Content ───
                page.Content().Column(col =>
                {
                    col.Spacing(6);

                    // ─── Summary Cards ───
                    col.Item().PaddingTop(8).Row(summaryRow =>
                    {
                        SummaryCard(summaryRow, "CUSTOMERS", $"{data.TotalCustomers}", null);
                        SummaryCard(summaryRow, "ADDITIONAL REVENUE", Money(gainTotal), Colors.Green.Medium);
                        SummaryCard(summaryRow, "LOSS", Money(lossTotal), Colors.Red.Medium);
                        SummaryCard(summaryRow, "NET", Money(netTotal), MoneyColor(netTotal));
                    });

                    if (data.Items.Count == 0)
                    {
                        col.Item().PaddingTop(20).AlignCenter()
                            .Text("No additional revenue or loss in this period.").FontSize(9).FontColor(Colors.Grey.Medium);
                        return;
                    }

                    // ─── SECTION 1: Additional revenue (above base price) ───
                    if (gainItems.Count > 0)
                    {
                        RenderSection(col,
                            "ADDITIONAL REVENUE — SOLD ABOVE BASE PRICE",
                            gainItems, gainTotal, "TOTAL ADDITIONAL REVENUE", Colors.Green.Darken2);
                    }

                    // ─── SECTION 2: Loss (below base price) — always on a new page ───
                    if (lossItems.Count > 0)
                    {
                        if (gainItems.Count > 0)
                            col.Item().PageBreak();

                        RenderSection(col,
                            "LOSS — SOLD BELOW BASE PRICE",
                            lossItems, lossTotal, "TOTAL LOSS", Colors.Red.Darken2);
                    }

                    // ─── Net summary (end of report) ───
                    col.Item().PaddingTop(10).EnsureSpace(60).Border(0.5f).Padding(6).Column(net =>
                    {
                        net.Spacing(3);
                        NetRow(net, "Additional revenue", gainTotal, false);
                        NetRow(net, "Loss", lossTotal, false);
                        net.Item().BorderTop(0.5f).PaddingTop(3);
                        NetRow(net, "NET TOTAL", netTotal, true);
                    });
                });

                // ─── Footer ───
                page.Footer()
                    .BorderTop(0.5f)
                    .PaddingTop(5)
                    .AlignCenter()
                    .Text(x =>
                    {
                        x.Span("Page ");
                        x.CurrentPageNumber();
                        x.Span(" of ");
                        x.TotalPages();
                        x.Span($" | Generated: {data.GeneratedAt:HH:mm:ss}");
                    });
            });
        }).GeneratePdf();
    }

    private static void SummaryCard(RowDescriptor row, string label, string value, string? color)
    {
        row.RelativeItem().Border(0.5f).Padding(5).Column(c =>
        {
            c.Item().Text(label).FontSize(7).FontColor(Colors.Grey.Medium);
            var text = c.Item().Text(value).FontSize(12).Bold();
            if (color != null) text.FontColor(color);
        });
    }

    private static void NetRow(ColumnDescriptor col, string label, decimal amount, bool bold)
    {
        col.Item().Row(r =>
        {
            var l = r.RelativeItem().Text(label).FontSize(bold ? 10 : 8);
            if (bold) l.Bold();
            var v = r.AutoItem().Text(Money(amount)).FontSize(bold ? 10 : 8).FontColor(MoneyColor(amount));
            if (bold) v.Bold();
        });
    }

    // One section = title bar + customer → date → items blocks + section total.
    // Same block layout as before (customer band travels with its first date
    // block; each date block is kept together where it fits).
    private static void RenderSection(
        ColumnDescriptor col,
        string title,
        List<AdditionalRevenueReportItemDto> items,
        decimal sectionTotal,
        string totalLabel,
        string titleColor)
    {
        // Section title bar
        col.Item().PaddingTop(6).BorderBottom(1).BorderColor(titleColor).PaddingBottom(3).Row(r =>
        {
            r.RelativeItem().Text(title).FontSize(11).Bold().FontColor(titleColor);
            r.AutoItem().Text($"{items.Select(i => i.CustomerId).Distinct().Count()} customers · {items.Count} items")
                .FontSize(8).FontColor(Colors.Grey.Darken1);
        });

        // Customer -> Date -> Items  (customers A-Z, dates oldest first)
        var customerGroups = items
            .GroupBy(i => new { i.CustomerId, i.CustomerName })
            .OrderBy(g => g.Key.CustomerName)
            .ToList();

        foreach (var customer in customerGroups)
        {
            var customerTotal = customer.Sum(i => i.AdditionalRevenue);
            var dateGroups = customer.GroupBy(i => i.OrderDate.Date).OrderBy(g => g.Key).ToList();
            var isFirstDay = true;

            foreach (var day in dateGroups)
            {
                var daySubtotal = day.Sum(i => i.AdditionalRevenue);
                var dayItems = day.OrderBy(i => i.ProductName).ToList();
                var showCustomerBand = isFirstDay;
                isFirstDay = false;

                // Minimum room needed to start this block on the current page.
                var minHeight = (showCustomerBand ? 22 : 0) + 18 + 16 + Math.Min(dayItems.Count, 3) * 15;

                col.Item().EnsureSpace(minHeight).Column(block =>
                {
                    block.Spacing(6);

                    if (showCustomerBand)
                    {
                        block.Item().Background(Colors.Grey.Lighten3).Padding(4).Row(r =>
                        {
                            r.RelativeItem().Text($"CUSTOMER: {customer.Key.CustomerName.ToUpper()}").FontSize(9).Bold();
                            r.AutoItem().Text($"Total: {Money(customerTotal)}").FontSize(8).Bold()
                                .FontColor(MoneyColor(customerTotal));
                        });
                    }

                    block.Item().Background(Colors.Grey.Lighten4).PaddingVertical(3).PaddingHorizontal(4).Row(r =>
                    {
                        r.RelativeItem().Text($"— {day.Key:dd-MM-yyyy} —").Bold();
                        r.AutoItem().Text($"Subtotal: {Money(daySubtotal)}").Bold()
                            .FontColor(MoneyColor(daySubtotal));
                    });

                    block.Item().Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.RelativeColumn(4);    // Product
                            columns.RelativeColumn(1);    // Qty
                            columns.RelativeColumn(1.3f); // Base
                            columns.RelativeColumn(1.3f); // Selling
                            columns.RelativeColumn(1.2f); // Unit size
                            columns.RelativeColumn(1.6f); // Add. revenue
                        });

                        table.Header(header =>
                        {
                            header.Cell().BorderBottom(0.5f).Padding(2).Text("PRODUCT").Bold();
                            header.Cell().BorderBottom(0.5f).Padding(2).AlignRight().Text("QTY").Bold();
                            header.Cell().BorderBottom(0.5f).Padding(2).AlignRight().Text("BASE").Bold();
                            header.Cell().BorderBottom(0.5f).Padding(2).AlignRight().Text("SELLING").Bold();
                            header.Cell().BorderBottom(0.5f).Padding(2).AlignRight().Text("UNIT SIZE").Bold();
                            header.Cell().BorderBottom(0.5f).Padding(2).AlignRight().Text("AMOUNT").Bold();
                        });

                        foreach (var item in dayItems)
                        {
                            table.Cell().BorderBottom(0.25f).Padding(2).Text(item.ProductName.ToUpper());
                            table.Cell().BorderBottom(0.25f).Padding(2).AlignRight().Text($"{item.Quantity:N0}");
                            table.Cell().BorderBottom(0.25f).Padding(2).AlignRight().Text(Money(item.BasePrice));
                            table.Cell().BorderBottom(0.25f).Padding(2).AlignRight().Text(Money(item.SellingPrice));
                            table.Cell().BorderBottom(0.25f).Padding(2).AlignRight().Text($"{item.UnitSize:N2}");
                            table.Cell().BorderBottom(0.25f).Padding(2).AlignRight().Text(Money(item.AdditionalRevenue))
                                .FontColor(MoneyColor(item.AdditionalRevenue));
                        }
                    });
                });
            }
        }

        // Section total
        col.Item().BorderTop(0.5f).PaddingTop(4).Row(r =>
        {
            r.RelativeItem().Text(totalLabel).FontSize(9).Bold();
            r.AutoItem().Text(Money(sectionTotal)).FontSize(9).Bold().FontColor(MoneyColor(sectionTotal));
        });
    }
}