CMB_70_phase5_check: Phase 5, the combined invoice end to end through the real API on SAC400

SAC400 ONLY (it refuses any other database). It COMMITS while it runs, then puts SAC400 back exactly:
  - before anything, it copies every application table into schema cmb70bak: the dbo WN_* tables, the tables the WN_* procedures,
    views and triggers use, and the tables the C# names; 181 tables. Every other table gets a fingerprint.
  - after each pass it restores every changed table from the copy (triggers off while it does, then on again as they were) and
    verifies: every copied table exact, every other table's fingerprint equal (WN_AuditLog is kept: it only grows).
  - at the end it drops cmb70bak. Identity values are not reseeded (the next ids stay higher).
It refuses to start if cmb70bak exists (a run stopped half way: run "restore"), if another session uses SAC400, or if the switch
is not off.

What runs
  The real WorkNest API, inside this program (WebApplicationFactory): its Program.cs, registrations, routes and controllers.
  Changed for the test so nothing leaves the machine and nothing runs by itself:
    - background services removed (the test calls the billing job itself);
    - e-mail, Hikvision, UniFi, GWN, WhatsApp: fakes that record the call;
    - every outgoing HTTP call refused, except a fake EzPay for 1Bill;
    - signed in as staff user 17 (super_admin, locations 1 and 2). The user's own e-mail is read from WN_Users and used only
      in memory, because some services find the actor by e-mail; it is never printed.
  The door-access run (WN_HIK_AccessSuspension_Run) runs inside a transaction that is always rolled back.
  Test 21 adds a CHECK constraint, CK_cmb70_force_failure, on WN_InvoiceBookings for one request, then drops it. "restore"
  also drops it if a run stopped there.

  Pass 1, switch off: one customer, three bookings, the billing job. Test 10.
  Pass 2, switch on: customers A-E, 17 bookings made through quotation, signing's conversion, first invoice, approval; then tests
  1-4, 6-9, 11, 13, 15-27, 29-35 and 38 of the build plan's Phase 5 list. See Tasks/combined_invoice_test_results.md.

Run (copy the folder outside the repo first if you like; it builds against E:/WN_APIs)
  dotnet run -- E:\WN_APIs\WorkNest.API\appsettings.Development.json run
Other modes: setup (pass 1 only), selftest (the snapshot restore on its own), restore (put SAC400 back after a stopped run).

Expect ALL PASS 88/88 and "PASS after the run: SAC400 identical". About 10 minutes.
The test dates are fixed (today = 15 Dec 2026, the generation day); the billing procedures use the real date, so on a much later
date the job's due list changes and some checks will need new dates.
