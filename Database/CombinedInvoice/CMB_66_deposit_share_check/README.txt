CMB_66 security deposit adjustment check (combined invoice step 4.5). SAC400 ONLY. EVERYTHING IS ROLLED BACK.

Needs: CMB_65 on the database, and SAC400 as on 15 Dec 2026 (invoice 599 pending approval and unpaid, not combined; no deposit request
on bookings 592, 597 or 598). The guards at the top stop the run otherwise.

Run:  dotnet run --project harness37.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json

Each case runs on one connection inside one transaction that is ALWAYS rolled back. A refusal under XACT_ABORT ends the transaction
on the server, so a refusal is always the last step of its case. Inside each case only:
  - 598's deposit: invoice 598 marked paid (1,750,000 free); 592's deposit: invoice 589 given a 300,000 deposit and marked paid;
  - invoice 599 (875,000) approved; in the C cases made combined: shares 598 = 600,000 (SortOrder 1), 592 = 275,000 (SortOrder 2).
Cases:
  N1  ordinary invoice: listed with its whole net; today's request asks for it all; approving it pays the invoice in full with a
      top-up invoice, as before; the rebuilt index still refuses a second open request on it.
  N2  ordinary invoice: another booking is told "The invoice does not belong to this booking."
  C1  combined: 598 sees 600,000 and 592 (not the header) sees 275,000 of 875,000; booking 597 does not see it.
  C2  combined: 598's request asks for 600,000, approving it makes 599 Partial with a part receipt (rent 565,714.29 + service
      34,285.71, no month), a 600,000 top-up for 598 alone and a balanced voucher; 592's request then pays the last 275,000: Paid.
  C2b combined: after its request is approved, 598 cannot ask again while 599 is Partial.
  C3  combined: both ask, then 100,000 is paid in cash: approving 598's request is refused, naming the 500,000 it can pay now.
  C4  combined: a room-end adjust of 300,000 for 592 is refused (its share is 275,000).
  C5  combined: a room-end adjust of 200,000 for 592 is made and approved: Partial, no top-up.
  C6  combined: 592's free deposit (100,000) is less than its share: not covered, and refused naming the share.
  C7  combined WHT invoice (type 6): not listed, and refused (a WHT invoice is paid in full or not at all).
  C8  combined: booking 597 is told "The invoice does not belong to this booking."
  C9  combined: nothing left for 598 (592 asked for 275,000, 600,000 paid in cash): not listed, and refused.
  C10 WN_SDA_CombinedShare with WHT 1,000.01: the shares' nets add up to the invoice net exactly; an ordinary invoice has no row.
  C11 combined: a refund request and a rejection work as before.
The access-card renewal on a full payment of a combined invoice is checked in the text (592 and 598 have no cards on SAC400; it is
the same statement as CMB_32's). The final checks: no new row in any posting table, no new audit row, and the test invoices,
deposits and access cards as before.

Result on SAC400, 15 Dec 2026: ALL PASS 64/64. Integrity identical to the baseline.
