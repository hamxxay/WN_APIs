CMB_58 booking shares check (combined invoice step 3.5). SAC400 ONLY: it makes and removes a test invoice.

Needs: SAC400 in its normal state (switch 'false', WN00003 KeepInvoicesSeparate 0, 592's row 2 InvoiceId NULL, no offer on bookings
592 and 598), pdftotext on the PATH (C:\msys64\mingw64\bin or Git's /mingw64/bin).

Run in three steps:
  1. BEFORE CMB_56 / CMB_57:  dotnet run --project harness33.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json snapshot <file>
     Runs every reader CMB_57 changes and saves a hash per call (no names): WN_vw_BookingSummary (all bookings),
     WN_GetBookingBillingSummary (every booking), WN_Bookings_GetList / _GetListFiltered, WN_Customers_GetOverview (every
     customer), WN_Ceo_Discounts (six periods), WN_Booking_TransferPreview (592, 598, any booking with an offer), and the C#
     DbRepository.GetBookingPaidAmountsDbAsync for every booking.
  2. Deploy CMB_56_booking_invoice_shares_view.txt, then CMB_57_booking_share_readers.txt (sqlcmd -I).
  3. AFTER:  dotnet run --project harness33.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json check <file> [<folder for the masked PDFs>]

What it checks:
  R   Every call gives the same result as before; the share view returns exactly the invoice rows (both EXCEPTs empty, ratio 1).
  S1  The April combined invoice of 592 + 598: two share rows, 315,000 and 875,000, ratios adding up to 1, no deposit on a share.
  S2  Rent invoiced per booking: 592 +315,000, 598 +875,000 (before CMB_57, 598 got nothing because the header names 592).
  S3  Nothing, half, 100,000 (odd split 26,470.59 / 73,529.41) and fully paid: each booking's paid and left to pay, in the view,
      the booking summary, the billing summary, the bookings list and the C# paid amounts; the shares always add up to the paid.
  S4  A confirmed payment on the combined invoice counts for each booking by its share (C#); an unconfirmed one for neither.
  S5  CEO discounts: one row per booking under its own room; the dashboard and the invoice records count the invoice once.
  S6  Offers: only 598's share has one. The transfer preview settles 598 on its offer rent and 592 on its own rent; the invoice
      detail lists the bookings with their offers; with no offer record the detail and the approval queue add the shares' offers;
      the PDF prints each offer in its section and none in the totals.
  Then: everything removed or restored; every reader gives the snapshot's result again.

Extra mode "overview <file>": calls WN_Customers_GetOverview for every customer six times (three after sp_recompile) and compares
  each with the snapshot. Its timeline result ends TOP (@Top) ... ORDER BY t.SortOn DESC with no tie-breaker, so rows with the same
  time may come back in another order after a new plan; this is how the first run's single R difference on the overview was ruled
  out as a CMB_57 change (six rounds identical to the snapshot, and the same run's restore check matched it).

Result on SAC400, 15 Dec 2026: run 1 134/135 (that overview order difference, right after the deploy); run 2 ALL PASS 135/135.
