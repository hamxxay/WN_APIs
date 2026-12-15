CMB_50_settings_check  (combined invoice, build plan step 2.8)
A console program that changes the combined-invoice switch and a customer's "keep invoices separate" option through the API
code on SAC400, and shows the builder respects both. It REFUSES to run on any database other than SAC400, and refuses when
SAC400 is not in the state it expects. Needs CMB_44 on the database.
  1. api/admin/billing-settings (BillingSettingsController, real repository and builder): read (off, scripts ready, every
     setting listed), turn on (saved, one WN_AuditLog row: old false -> new true), read again, turn on again ("already on").
     The other billing settings are not touched.
  2. The customer option through CustomerService (real DbRepository, WN_Customers_Update with CMB_44), customer WN00003:
     read (off), turn on (saved, returned, read back, audited by the customer trigger), the booking form trying to turn it
     off is refused, staff turn it off.
  3. The builder (592 and 598 lined up for April 2027, as in CMB_47-49):
     switch on + kept separate -> not combined ("The customer's invoices are kept separate."), nothing made;
     switch on + option off    -> the combined invoice INV-REC-C592-20270401 (then removed);
     switch off (through the API) -> not combined ("Combined invoices are switched off."), nothing made.
The clean-up steps run one by one. At the end it checks the switch, the option, the customer row and its user row (as hashes,
timestamps aside: they hold personal details, which are never printed), the other settings, the schedule rows and bookings
of 592/598, and that no new row is left in any table an invoice touches. Audit rows are kept (the switch's three changes,
the customer's two, the user's timestamps).

Run it from a copy OUTSIDE the repo folder:  dotnet run -- "E:/WN_APIs/WorkNest.API/appsettings.Development.json"
SAC400 2026-12-15: ALL PASS 44/44 (run twice). Afterwards CMB_47 53/53, CMB_48 35/35 and CMB_49 49/49 still pass, and the
Phase 1.5 integrity checks are identical to the baseline.
