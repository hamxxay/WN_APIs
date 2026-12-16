Combined invoice: database scripts (E:\WN_APIs\Database\CombinedInvoice, branch feature/combined-invoice, 15 Dec 2026)

The Desktop folder CombinedInvoice_Scripts holds ONLY the scripts under "Order" below, and nothing else: their CMB numbers are the
run order, so sorted by name they are in order. The checks, this file, CMB_INVENTORY and the undo copies are kept here only.

All of these have been run on SAC400 only. Do NOT run anything on live until the owner says so.
Run every script with QUOTED_IDENTIFIER ON. SSMS and DBeaver set it by default. With sqlcmd, add -I.
Run each file as ONE batch (select all, execute).

Order
  CMB_00_check.txt          READ ONLY. Lists the customers whose bookings would combine, and why others would not.
                            Live needs the owner's permission.
  CMB_01_tables.txt         Adds the share table WN_InvoiceBookings, WN_InvoiceLines.BookingId and
                            WN_Customers.KeepInvoicesSeparate, plus the setting CombineInvoices = 'false'.
                            Safe to run again.
  CMB_02_view.txt           Creates the view WN_vw_InvoiceBookings, which coverage queries read by booking.
  CMB_10 ... CMB_34         The 25 procedures changed to read the view. Run them in number order.
  CMB_40_resolve_accounts.txt  Adds the function dbo.WN_Invoice_ResolveAccounts: the ledger heads a booking's rent
                            invoice posts to (step 2.3). Changes nothing else. Undo: DROP FUNCTION dbo.WN_Invoice_ResolveAccounts.
  CMB_42_post_combined_voucher.txt  Adds the procedure dbo.WN_Invoice_PostCombinedVoucher: the voucher of a combined
                            invoice (step 2.4). Nothing calls it yet. Undo: DROP PROCEDURE dbo.WN_Invoice_PostCombinedVoucher.
  CMB_43_insert_invoice_line.txt  Adds an optional last parameter @BookingId to dbo.WN_InsertInvoiceLine, so each line of a
                            combined invoice names its booking (step 2.5). Callers that do not pass it are unchanged.
                            Undo: run _undo_20261215\WN_InsertInvoiceLine.txt with CREATE changed to CREATE OR ALTER.
  CMB_44_customer_option.txt  Adds an optional last parameter @KeepInvoicesSeparate to dbo.WN_Customers_Update, so staff can
                            keep a customer's invoices separate (step 2.8). NULL (every existing caller) leaves it unchanged.
                            Needs CMB_01. Undo: run _undo_20261215\WN_Customers_Update.txt with CREATE changed to CREATE OR ALTER.
  CMB_45_WN_InvoiceBookings_GetByInvoice.txt  Adds the procedure dbo.WN_InvoiceBookings_GetByInvoice: the bookings of a
                            combined invoice for its PDF (step 3.2). Reads only. Needs CMB_01.
                            Undo: DROP PROCEDURE dbo.WN_InvoiceBookings_GetByInvoice.
  CMB_54_invoice_lists.txt    Adds a BookingNumbers column and a booking-number search to five invoice lists: WN_Invoices_GetList,
                            WN_GetInvoicesListFiltered, WN_GetInvoicesList, WN_Invoices_GetApprovalQueue, WN_FeeReceipts_GetUnpaidInvoices
                            (step 3.4). Needs CMB_01, CMB_02. GO separates the five. Built from the SAC400 texts: on live, compare each
                            with the live text first (see the header; WN_GetInvoicesList very likely differs).
                            Undo: run _undo_20261215\<procedure>.txt for each, with CREATE changed to CREATE OR ALTER.
  CMB_56_booking_invoice_shares_view.txt  Adds the view dbo.WN_vw_BookingInvoiceShares: every invoice per booking, with the
                            booking's share of a combined invoice (its total, discount, offer part; the paid split by share, the
                            owner's decision of 15 Dec 2026, display only) (step 3.5). Needs CMB_01, CMB_02.
                            Undo (after CMB_57's undo): DROP VIEW dbo.WN_vw_BookingInvoiceShares.
  CMB_57_booking_share_readers.txt  Makes five readers "by booking" read the share view: WN_vw_BookingSummary,
                            WN_GetBookingBillingSummary, WN_Ceo_Discounts, WN_Booking_TransferPreview, WN_Booking_TransferSpace
                            (step 3.5). Needs CMB_56, CMB_21, CMB_22. GO separates the five. Built from the SAC400 texts: on live,
                            compare each with the live text first (see the header).
                            Undo: run _undo_20261215\WN_vw_BookingSummary.txt, WN_GetBookingBillingSummary.txt and
                            WN_Ceo_Discounts.txt with CREATE changed to CREATE OR ALTER, and CMB_21 and CMB_22 again.
  CMB_61_transfer_messages.txt  Transfer refusals name a combined invoice (step 4.3): adds the function
                            dbo.WN_CombinedInvoiceBlockNote, and the refusal message of seven transfer procedures adds it
                            (WN_Booking_TransferPreview, WN_Booking_TransferSpace, WN_BookingRoom_Transfer, WN_TransferRequest_Create,
                            _AcceptWithSpace, _FinalizeInternal; WN_BookingRoom_TransferPreview gets a last column CombinedInvoiceNote).
                            Every other refusal reads as before. Needs CMB_01, CMB_02, CMB_21 to CMB_27 and CMB_57. GO separates the
                            objects. Built from the SAC400 texts after CMB_57: on live, compare each with the live text first.
                            Undo: run _undo_20261215\<procedure>_before_CMB_61.txt for each with CREATE changed to CREATE OR ALTER,
                            then DROP FUNCTION dbo.WN_CombinedInvoiceBlockNote.
  CMB_63_custom_invoice_replace.txt  A custom invoice cannot replace a combined invoice (step 4.4): WN_CustomInvoice_Insert refuses
                            one, naming it and its bookings, before anything is written (CMB_30 already leaves them out of the
                            list). Needs CMB_01. Built from the SAC400 text: on live, compare it with the live text first.
                            Undo: run _undo_20261215\WN_CustomInvoice_Insert.txt with CREATE changed to CREATE OR ALTER.
  CMB_65_deposit_share.txt  Security deposit adjustment on a combined invoice (step 4.5): a booking's deposit pays at most its own
                            share. Adds the function dbo.WN_SDA_CombinedShare; rebuilds index UX_WN_SDA_OpenPerInvoice on
                            (InvoiceId, BookingId), same name and filter; changes WN_SDA_Context (every booking on a combined invoice
                            sees it with its share; three new last columns), WN_SDA_Request_Create and WN_SDA_Request_Decide.
                            Ordinary invoices, refunds and rejections as before. Needs CMB_01 and the SDA / MRQ deposit objects.
                            Built from the SAC400 texts: on live, compare each with the live text first. The MultiRoom
                            CHECK_ALL_INSTALLED fingerprint will report these three procedures as changed (expected).
                            Undo: run _undo_20261215\WN_SDA_Context.txt, WN_SDA_Request_Create.txt and WN_SDA_Request_Decide.txt with
                            CREATE changed to CREATE OR ALTER, DROP FUNCTION dbo.WN_SDA_CombinedShare, and put the index back as the
                            header of CMB_65 says.
  CMB_66a_one_time_discounts_table.txt  Creates the table dbo.WN_OneTimeDiscounts where it is missing (live, 16 Dec 2026), as on
                            SAC400; does nothing where it exists. Then lists, reading only, what the database still lacks for
                            one-time discounts end to end. Undo (empty table only, after CMB_67's undo): DROP TABLE dbo.WN_OneTimeDiscounts.
  CMB_67_one_time_discount.txt  One-time discounts on a combined invoice (step 4.6): adds the function
                            dbo.WN_CombinedInvoice_PendingOneTimeDiscounts and the procedures dbo.WN_CombinedInvoice_ClaimOneTimeDiscount
                            and dbo.WN_CombinedInvoice_FinishOneTimeDiscount; changes nothing else. The API with step 4.6 uses them to
                            take each booking's discount off its own share; without them it bills such a booking on its own, as before.
                            Needs CMB_01, CMB_02 and CMB_43. Undo (after the API without step 4.6 is back): drop the three objects.
  CMB_73_record_payment_checks.txt  Audit fixes 4 and 5 (16 Dec 2026), after CMB_31: dbo.WN_RecordInvoicePayment pays a WHT invoice
                            at its net due (total less WHT, as One Bill), refuses more than is owed, a repeated reference and a
                            double click, and saves the chosen payment method (adds the Cheque method if missing). On SAC400.
                            Undo: run CMB_31 again.
  CMB_74_wht_stuck_invoices.txt  One-time correction after CMB_73: WHT invoices left "Partial" although the net amount
                            was paid. @Apply = 0 (as saved) only lists them; @Apply = 1 sets them to Paid in one transaction
                            and keeps the old statuses in dbo.WN_CMB74_Undo. Does not open door cards (lists closed ones).
                            SAC400 has one (592); tested with @Apply = 1 inside a rolled-back transaction. Undo: in the header.

Checks (they change nothing or roll everything back, except CMB_47 to CMB_62 and CMB_68: see below)
  CMB_35_repository_check\    A C# console check of the combined-invoice repository (step 2.2). See the README inside it.
                              Expect 23 passed.
  CMB_36_csharp_compare.txt   Checks that the C# queries give the same answer through the view as through the table.
  CMB_37_csharp_rollback.txt  Tests the C# queries with a combined invoice. Rolled back. Expect 9/9 PASS.
  CMB_38_test_rollback.txt    Tests the procedures with a combined invoice. Rolled back. Expect 9/9 PASS.
  CMB_39_compare.txt          Compares the procedures before and after: same output for 515 read-only calls.
  CMB_41_check_resolver.txt   READ ONLY. Compares the CMB_40 function with what each invoice's voucher posted, over 12 months.
                              SAC400: 11 differences, all 6-8 Oct 2026 and explained (see the build plan, step 2.3).
  CMB_46_test_voucher_rollback.txt  Tests the combined voucher on hand-made invoices. Rolled back. Expect ALL PASS 20/20.
  CMB_47_builder_check\       A C# console test of the combined-invoice builder (step 2.5). SAC400 ONLY: it COMMITS for a few
                              seconds (switch on, one schedule row moved, one real combined invoice for 592 + 598), then
                              removes all of it and checks that nothing is left. See the README inside it. Expect ALL PASS 53/53.
  CMB_48_billing_job_check\   A C# console test of the billing job with combined invoices (step 2.6). SAC400 ONLY: it COMMITS for a
                              few seconds (four runs over 592, 598 and 554), removing every invoice after each run, then checks that
                              nothing is left. See the README inside it. Expect ALL PASS 35/35.
  CMB_49_manual_buttons_check\ A C# console test of the two manual buttons (generate-recurring-invoice and generate-next-invoice)
                              with combined invoices (step 2.7). SAC400 ONLY: it COMMITS for a few seconds per scenario over 592
                              and 598, removing every invoice after each, then checks that nothing is left. See the README inside
                              it. Expect ALL PASS 49/49.
  CMB_50_settings_check\       A C# console test of the switch (api/admin/billing-settings) and the customer option (step 2.8).
                              SAC400 ONLY, needs CMB_44: it COMMITS for a few seconds (the switch, WN00003's option, one combined
                              invoice), restores and removes it all, then checks. See the README inside it. Expect ALL PASS 44/44.
  CMB_51_forecast_check\       A C# console test of the forecast staff see when a booking is made (step 3.1). SAC400 ONLY: reads,
                              except the switch, WN00003's option and 592's March row for a moment (all restored). Expect ALL PASS 16/16.
  CMB_52_pdf_check\            A C# console test of the combined invoice PDF (step 3.2). SAC400 ONLY, needs CMB_45 and pdftotext: it
                              COMMITS for a few seconds (one combined invoice, the switch, 592's March row, location 2's 1Bill switch;
                              all removed or restored). Run render_old first: see the README inside. Expect ALL PASS 52/52.
  CMB_53_email_check\          A C# console test of the invoice e-mail (step 3.3). SAC400 ONLY, needs CMB_45; sends NO e-mail (fakes).
                              It COMMITS for a few seconds (one combined invoice, one delivery-queue row at example.invalid, the switch,
                              592's March row; all removed or restored). Expect ALL PASS 33/33.
  CMB_55_lists_check\          A C# console test of the invoice lists (step 3.4). SAC400 ONLY. Take its snapshot BEFORE CMB_54, then
                              deploy CMB_54, then run its check: see the README inside. It COMMITS for a few seconds (one combined
                              invoice, the switch, 592's March row; all removed or restored). Expect ALL PASS 114/114.
  CMB_58_shares_check\         A C# console test of the booking shares (step 3.5). SAC400 ONLY. Take its snapshot BEFORE CMB_56 and
                              CMB_57, deploy them, then run its check: see the README inside. It COMMITS for a few seconds (one
                              combined invoice, a test payment, the switch, 592's March row, offer columns of 592 and 598; all removed
                              or restored). Expect ALL PASS 135/135.
  CMB_59_bills_check\          A C# console test of the customer bills and door notice (step 3.6; no script to deploy). SAC400 ONLY:
                              it COMMITS for a few seconds (one combined invoice, the switch, 592's March row; all removed or
                              restored); the door suspension is faked, never written. Expect ALL PASS 33/33.
  CMB_60_end_check\            A C# console test of ending a booking on a combined invoice (step 4.1; no script to deploy). SAC400
                              ONLY: it COMMITS for a few seconds per case (invoices, end records; all removed, schedule rows and
                              bookings written back); door removal is faked. Expect ALL PASS 94/94.
  CMB_62_transfer_messages_check\  A C# console test of the transfer and customer-change refusals (step 4.3, after CMB_61). SAC400 ONLY:
                              it COMMITS for a few seconds per case (an invoice; all removed); each procedure runs inside a
                              transaction that is always rolled back. Expect ALL PASS 51/51.
  CMB_64_custom_invoice_check.txt  Tests the custom invoice replacement with a combined invoice (step 4.4, after CMB_63). Rolled
                              back. Expect ALL PASS 6/6.
  CMB_66_deposit_share_check\  A C# console test of the deposit adjustment on a combined invoice (step 4.5, after CMB_65). SAC400
                              ONLY; every case is rolled back. See the README inside. Expect ALL PASS 64/64.
  CMB_68_one_time_discount_check\  A C# console test of one-time discounts on a combined invoice (step 4.6, after CMB_67). SAC400
                              ONLY: it COMMITS for a few seconds (one combined invoice, three test discounts, the switch, 592's March row;
                              all removed or restored). See the README inside. Expect ALL PASS 31/31.
  CMB_69_integrity_check\     A C# console test of the combined-invoice checks 16 - 19 in Database\Diagnostics_Invoice_Integrity.txt
                              (step 4.7). SAC400 ONLY; one transaction, always rolled back. See the README inside. Expect ALL PASS 15/15.
                              The Diagnostics file is read-only and is not a deploy script: run it after any test that makes an invoice.
  CMB_70_phase5_check\        Phase 5: the whole feature end to end through the real API, in the test process (no script to deploy).
                              SAC400 ONLY: it COMMITS while it runs (test customers, bookings, invoices, payments), then restores every
                              application table from its own copy and verifies SAC400 is identical. See the README inside and
                              Tasks/combined_invoice_test_results.md. Expect ALL PASS 88/88.
  CMB_71_browser_check\       The staff site's combined-invoice screens in a real browser (Chromium) against SAC400, through the same
                              test API on port 5200 (no script to deploy). SAC400 ONLY: COMMITS while it runs, then restores and verifies
                              SAC400, as CMB_70. See the README inside.
  CMB_73_precheck.txt         READ ONLY: before CMB_73 / CMB_74, lists what they use (WN_InvoiceBookings, WN_RecordInvoicePayment,
                              columns, status and method rows) as OK or MISSING. SAC400: all OK.
  CMB_73_check.txt            Tests CMB_73 (payments: WHT net due, overpayment, repeats, method). SAC400 ONLY; refusals change
                              nothing and every payment is rolled back. Expect 15 PASS.
  CMB_73_booking_check\       A C# console test of the booking insert (audit fixes 7 and 8: one transaction, the pending payment
                              record). SAC400 ONLY: it COMMITS while it runs, then restores every application table with CMB_70's
                              snapshot and verifies SAC400 is identical. Usage in Program.cs. Expect ALL PASS 10/10.
  CMB_INVENTORY.txt           Lists every database object and C# place that reads invoices by booking.

Undo
  _undo_20261215\<procedure>.txt holds each procedure as it was on SAC400 before the change.
  To undo one, run its file with CREATE changed to CREATE OR ALTER.
  CMB_01 and CMB_02 only add objects. While the switch stays 'false', nothing uses the share table.

The SAC400 test data in CMB_37 and CMB_38 (invoices 578 and 579, bookings 546 and 547) must be changed
before running those tests on another database.

Found on SAC400 in step 2.5: FK_WN_InvoiceLines_Invoice is DISABLED, so deleting an invoice does not delete its lines.
Check it on live:  SELECT name, is_disabled FROM sys.foreign_keys WHERE name = N'FK_WN_InvoiceLines_Invoice';
