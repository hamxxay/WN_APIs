CMB_71_browser_check: the staff site's combined-invoice screens in a real browser, against SAC400

SAC400 ONLY (it refuses any other database). Like CMB_70 it COMMITS while it runs and puts SAC400 back exactly at the end (it uses
CMB_70's copy-and-restore, schema cmb70bak). Keep this folder next to CMB_70_phase5_check: it compiles CMB_70's TestHost.cs,
Snapshot.cs, Phase5.cs and Scenarios.cs.

What it does
  serve: copies SAC400, makes the Phase 5 test data (customers A-E, 17 bookings, switch on, the billing job), then serves the real API on
         http://localhost:5200 for the staff site's development build (http://localhost:4200). As in CMB_70: e-mail, door machines, UniFi,
         GWN, WhatsApp are fakes; every outgoing request is refused except a GET of Google's public signing keys (staff sign-in checks
         Firebase tokens with them); no background job runs. A request with the X-Test-User header uses the test sign-in; anything else
         uses the API's own JWT check, so staff can also sign in on the normal login page.
         Writes <work>/session.json (a token signed by the API's IJwtService for super admin user 2, and the test ids; deleted at the end)
         and waits for the file <work>/stop (or 8 hours). Then restores SAC400 and verifies it.
  resume: the same, on the copy and test data of a serve whose process was stopped without restoring (to run newer API code on the
         same data).
  restore: puts SAC400 back after a run that stopped half way.

Run
  1. dotnet run -- E:\WN_APIs\WorkNest.API\appsettings.Development.json serve <work folder>      (wait for READY)
  2. In E:\WorkNest_FE: npx ng serve --port 4200   (not npm start: its set-env step rewrites src/environments/environment.ts)
  3. node checks.mjs <work folder>          the checks below, in Chromium (Playwright from E:/DigitalInvoice500-frontend)
     node checks.mjs <work folder> bookings   one step only (steps: billing-settings, approvals, generate, invoices, fee-receipts,
                                              customers, bookings). Approvals and generate change the data: run them once per serve.
     node scout.mjs <work folder>           screenshots and page text of each screen, no checks
  4. Create the file <work folder>\stop; the host restores SAC400 and prints "PASS  after the run: SAC400 identical".

Checks (checks.mjs)
  Billing Settings: the switch reads On; turning it off asks first; off, then on again.
  Invoice Approvals: A's January combined invoice is listed as "Bookings #A1, #A2, #A3"; its review shows "One invoice for 3 bookings"
    with a row per booking; it is approved.
  Generate Recurring Invoice on #A2: "Combined invoice ... for bookings #A1, #A2, #A3 and #A4", waiting for approval, never "sent".
  Invoices: the details pop-up shows the bookings table.
  Fee Receipts: the picker and the selected invoice name every booking.
  Customers: "Keep invoices separate" ticked for D, not for A.
  Bookings: the "Monthly invoice" note: combined (A3), every 3 months (A6), withholding tax (A7), kept separate (D1).
  No API call answers an error.
Results of 16 Dec 2026: see Tasks/combined_invoice_test_results.md ("Browser test").
