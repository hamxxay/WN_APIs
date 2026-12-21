OPT_00 equivalence harness (plan: Tasks/sp_api_optimization_plan.md, step 0.3). SAC400 ONLY: it refuses any other database.

What it proves: for the same inputs, an "old" side and a "new" side behave the same.
  Phase 4 (SQL out of C#): old = the SQL text exactly as the C# sends it today, new = the new WN_ procedure.
  Phase 3 (procedure changes): old = the old text kept as <name>_OLD on SAC400, new = the changed procedure.
It compares every result set (column names and types, rows, order), the rows affected, the error (number and message), and for a write
the rows written (read back by the case's snapshot query inside the transaction). Each side runs in its own transaction that is ALWAYS
rolled back, and for a write the snapshot is taken again afterwards to prove nothing was left changed. Values are never printed: a
difference names the result set, row number and column only. Rolled-back inserts still use up identity numbers (gaps on SAC400).

Run:  dotnet run -- E:/WN_APIs/WorkNest.API/appsettings.Development.json cases/
      (or one file: cases/00_self_test.json). Exit code 0 = every case met its expectation.

A case (one JSON entry in cases/*.json; // comments allowed):
  name                 what it checks
  kind                 "read" (default) or "write"
  old / new            { "sql": "..." } or { "proc": "dbo.WN_..." }. In old sql, {Name} is replaced by the value as a literal, the way
                       the C# interpolates it today (numbers and "1,2,3" lists only; anything else is refused).
  params               { "Name": "Int" | "NVarChar(200)" | "NVarChar(MAX)" | "Decimal(18,2)" | "DateTime2" | "UniqueIdentifier" | ... }
  paramSets            literal inputs: [ { "Name": value, ... }, ... ]
  paramSql             real inputs: a query whose rows are parameter sets (column names = parameter names); maxSets caps it (25)
  ordered, orderKeys   compare rows in order; rows tied on the orderKeys columns may come in any order (ORDER BY ties)
  ignoreColumns        columns that differ by nature (identity values, SYSDATETIME stamps)
  snapshot             write cases: a query that reads back the rows the statement writes (same parameters)
  compareRowsAffected  default true. Set false only when the C# never reads ExecuteNonQuery's count: a procedure with SET NOCOUNT ON
                       returns -1 where the inline SQL returned the count.
  setup                session-only batches (# tables, # procedures) run before both sides; for the self-test and stand-ins only
  seed                 a batch run inside each side's transaction, before it, so rolled back with it: sample rows where SAC400 has
                       none (fixed ids under IDENTITY_INSERT, so both sides see the same rows)
  noTransaction        true: each side runs without the harness's transaction. Only for a branch that writes nothing and opens and
                       rolls back its own transaction (in a procedure that ROLLBACK raises 266 under an outer transaction; the API
                       has none). Needs kind "write", a snapshot, the state check and no seed: a change to the rows fails the case.
  expect               "pass" (default) or "fail" (self-test cases that must be caught)

Cases:
  00_self_test.json                       the harness's own test, temporary objects only (nothing on SAC400): equal reads and writes
                                          pass; a changed value, order, decimal scale, column name, write, row count, error and a
                                          statement that commits on its own are all caught; a missing procedure is skipped, not passed.
  01_example_quotation_activities.json    DbRepository.GetQuotationActivitiesAsync, both forms of its interpolated SQL, against a
                                          temporary stand-in procedure, on real SAC400 rows (15 inputs each).

Result on SAC400, 19 Dec 2026 (batches 12 to 30 added 21 Dec 2026): ALL PASS, 512 met, 0 not met, 1 skipped (the deliberate missing-procedure case):
self-test, the example, cases/SQLMOVE_01_quotations.json (22 cases), cases/SQLMOVE_02_users_access.json (21 cases),
cases/SQLMOVE_03_customers_agreements.json (14 cases), cases/SQLMOVE_04_bookings_billing.json (8 cases),
cases/SQLMOVE_05_hik_unifi.json (16 cases), cases/SQLMOVE_06_access_cards_people.json (6 cases)
and cases/SQLMOVE_07_hik_unifi_writes.json (15 write cases; the audit triggers, disabled on SAC400, are enabled inside each
side's rolled-back transaction) cases/SQLMOVE_08_users_people_roles.json (9 write cases), cases/SQLMOVE_09_agreements_bookings_writes.json (16 cases)
and cases/SQLMOVE_10_small_repositories.json (29 cases; session-context cases clear it before each side and compare
its values and their types) and cases/SQLMOVE_11_invoice_api.json (10 cases) and cases/SQLMOVE_12_day_pass.json (43 cases; seeded day passes) and cases/SQLMOVE_13_booking_ends.json (34 cases; seeded ends) and cases/SQLMOVE_14_rent_schedule.json (17 cases; seeded change requests) and cases/SQLMOVE_15_invoice_content_quotation_approval.json (17 cases; seeded drafts, one noTransaction case) and cases/SQLMOVE_16_rooms_gwn_small.json (29 cases; seeded Grandstream rows, room rows, opening entries, an extra room) and cases/SQLMOVE_17_transfers_invoices.json (22 cases; seeded transfer requests, credit movements, room rows and the CombineInvoices setting) and cases/SQLMOVE_19_dbrepository_fallbacks.json (27 cases; DbRepository statements in their installed form, old SQL cut out of the C#; writes compare the audit rows too). and cases/SQLMOVE_20_hik_fallbacks.json (19 cases; door-device statements in their installed form, one machine without a location seeded; tied orders compare unordered). and cases/SQLMOVE_21_dashboard_fallbacks.json (10 cases; dashboard and sidebar badges, old SQL cut from the C#; row counts of table-variable inserts not compared). and cases/SQLMOVE_22_rent_schedule_fallbacks.json (15 cases; a booking's rent table, old SQL cut from the C#; the save upsert has row-exists and row-is-new cases). and cases/SQLMOVE_23_booking_end_fallbacks.json (17 cases; End booking and End room, old SQL cut from the C#; writes compare the rows and audit rows they touch). and cases/SQLMOVE_24_employee_history_quotation_approval.json (16 cases; employee history as one 8-statement batch, the approvals list once per filter variant, the three count-reading updates compare the count). and cases/SQLMOVE_25_rooms_combined_employees.json (9 cases; old SQL built from the C# strings in their installed form; seeds make multi-room bookings, room rent rows and a keep-separate customer). and cases/SQLMOVE_26_multiroom_invoice_reception.json (8 cases; one proves the reuse of WN_Bookings_IsMultiRoom; seeds make tour dates, check-ins and room invoice lines). and cases/SQLMOVE_27_onebill_offer_snapshot_quotation_schedule.json (16 cases; one per table where the C# named the table; seeds make offer snapshots). and cases/SQLMOVE_28_space_hold_transfer_credit_history.json (17 cases; the space-free check with and without the lock step; the transfer history once per filter variant; the consume case ignores the new movement id). and cases/SQLMOVE_29_remaining_statements.json (15 cases; the last statements; two prove reuse (WN_Quotations_GetDiscountMode, WN_SecurityDeposit_CustomerLookupScoped without locations); seeds make one-time discounts, issued notices, a day pass and room rent rows). and cases/SQLMOVE_30_day_pass_booking_insert.json (1 case; the day-pass booking row, moved and fixed: old = the C# text with OUTPUT ... INTO, because the C# text fails with Msg 334; the new Id and IdGUID are not compared, the snapshot compares the rows written). "{v:Name}" in an old sql is a VALUES list
of number pairs, "(1, 2), (3, NULL)".
orderKeys apply to each result set that has those columns; a result set with none of them (such as a count
before the page) is compared in its order as it is.
