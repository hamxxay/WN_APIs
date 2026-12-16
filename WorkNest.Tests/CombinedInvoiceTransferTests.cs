using WorkNest.Application.DTOs.Transfer;
using WorkNest.Application.Services.Transfers;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices, step 4.3: a room transfer refused for unpaid invoices names a combined invoice (CMB_61's note).</summary>
public class CombinedInvoiceTransferTests
{
    private const string Note = " Invoice INV-REC-C592-20270401 is one invoice for bookings #592, #598: it must be paid in full before any of them can be transferred.";

    private static RoomTransferFacts Facts(int blocking, string note) => new()
    {
        LocationId = 1, NewLocationId = 1, NewIsActive = true, RoomStatus = "Active", NewSpaceId = 85, NewSpaceName = "Office 85",
        RoomStart = new DateTime(2026, 12, 15), ContractEnd = new DateTime(2027, 12, 14), MonthlyRent = 100000m, TargetDiscountCap = 100m,
        BlockingInvoiceCount = blocking, CombinedInvoiceNote = note
    };

    private static readonly TransferPlanRequest Request = new() { BookingId = 598, NewSpaceId = 85, EffectiveDate = new DateTime(2027, 5, 1) };

    [Fact]
    public void A_combined_invoice_is_named_after_the_unpaid_count()
    {
        var errors = RoomTransferRules.Check(Facts(1, Note), Request);
        Assert.Contains("Transfer blocked: 1 unpaid invoice(s) exist on this booking." + Note, errors);
    }

    [Fact]
    public void Without_a_combined_invoice_the_refusal_is_unchanged()
    {
        var errors = RoomTransferRules.Check(Facts(2, ""), Request);
        Assert.Contains("Transfer blocked: 2 unpaid invoice(s) exist on this booking.", errors);
    }

    [Fact]
    public void Nothing_unpaid_means_no_refusal_even_with_a_stray_note()
    {
        var errors = RoomTransferRules.Check(Facts(0, Note), Request);
        Assert.DoesNotContain(errors, e => e.StartsWith("Transfer blocked", StringComparison.Ordinal));
    }
}
