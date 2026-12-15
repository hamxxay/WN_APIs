CMB_51_forecast_check  (combined invoice, build plan step 3.1)
A console program that runs the combined-invoice forecast (what staff are told when a booking is made, and on the booking
page) on real SAC400 bookings. It REFUSES to run on any database other than SAC400, and refuses when SAC400 is not in the
state it expects. It writes nothing but the switch, WN00003's option and, for a moment, 592's March row, all restored.
  switch off                       -> 592: "Combined invoices are switched off."
  switch on                        -> 592: "... will be combined with #598 from April 2027." and 598 the same with #592
                                      (592 bills March alone first). Today the bill rules give 598 alone; once 592's March is
                                      billed, the bill rules for April give 592 + 598, as the forecast said.
  595 (WN00018, no first invoice)  -> judged from the month after its first-invoice period (March 2027).
  booking details 592 (staff)      -> combinedWith, combinedFrom and combinedInvoiceMessage, the same answer.
  WN00003 keeps invoices separate  -> "The customer's invoices are kept separate." (forecast and details).
Afterwards it checks the switch, the option, and that bookings, schedules, invoices, shares and vouchers are unchanged.

Run it from a copy OUTSIDE the repo folder:  dotnet run -- "E:/WN_APIs/WorkNest.API/appsettings.Development.json"
SAC400 2026-12-15: ALL PASS 16/16 (the first run: 13/14, the test compared with today's bill instead of April's; fixed).
