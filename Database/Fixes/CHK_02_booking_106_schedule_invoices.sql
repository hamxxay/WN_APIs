-- CHK_02: read-only look at booking 106 (Qasim Khan, DNL - Office 304, transfer effective 01-Dec-2026).
-- Rows 1-2 (Dec 2026, Jan 2027) show INV-2026-00309 (locked); the Recurring tab bills Feb 2027 onward.
-- Changes nothing: SELECTs only.

DECLARE @BookingId INT = 106;

-- 1. Booking
SELECT * FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @BookingId;

-- 2. Transfer that made (or left) this booking
SELECT * FROM dbo.WN_BookingTransfers WITH (NOLOCK)
WHERE NewBookingId = @BookingId OR OldBookingId = @BookingId;

-- 3. Rent schedule rows, with the status of the invoice each row points to (40 = deleted, 5 / 86 = cancelled)
SELECT s.RowNo, s.InvoiceId, i.InvoiceNumber, i.StatusId AS InvoiceStatusId, i.ApprovalStatus,
       CASE WHEN s.InvoiceId IS NULL THEN 'open'
            WHEN i.Id IS NULL THEN 'invoice missing'
            WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86) THEN 'DEAD invoice - row still locked'
            ELSE 'live invoice' END AS RowState,
       s.*
FROM dbo.WN_BookingSchedule s WITH (NOLOCK)
LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId
WHERE s.BookingId = @BookingId
ORDER BY s.RowNo;

-- 4. Every invoice of the booking, deleted ones too
SELECT i.Id, i.InvoiceNumber, i.StatusId, i.ApprovalStatus, i.BillingPeriodStart, i.BillingPeriodEnd,
       i.GrandTotal, i.CreatedOn, i.UpdatedOn
FROM dbo.WN_Invoices i WITH (NOLOCK)
WHERE i.BookingId = @BookingId
ORDER BY i.Id;

-- 5. The invoice the screen shows on rows 1-2
SELECT * FROM dbo.WN_Invoices WITH (NOLOCK) WHERE InvoiceNumber = N'INV-2026-00309';

-- 6. Old booking (87, before the transfer): its invoices, deleted ones too (40 = deleted, 5 / 86 = cancelled)
DECLARE @OldBookingId INT = (SELECT TOP 1 OldBookingId FROM dbo.WN_BookingTransfers WITH (NOLOCK) WHERE NewBookingId = @BookingId ORDER BY Id DESC);
SELECT i.Id, i.InvoiceNumber, i.StatusId, i.ApprovalStatus, i.BillingPeriodStart, i.BillingPeriodEnd,
       i.GrandTotal, i.PaidTotal, i.BalanceDue, i.CreatedOn, i.UpdatedOn, i.Notes
FROM dbo.WN_Invoices i WITH (NOLOCK)
WHERE i.BookingId = @OldBookingId
ORDER BY i.Id;

-- 7. Old booking's rent schedule rows
SELECT s.RowNo, s.PeriodStart, s.PeriodEnd, s.RentAfterDiscount, s.Total, s.InvoiceId, i.InvoiceNumber, i.StatusId AS InvoiceStatusId
FROM dbo.WN_BookingSchedule s WITH (NOLOCK)
LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId
WHERE s.BookingId = @OldBookingId
ORDER BY s.RowNo;
