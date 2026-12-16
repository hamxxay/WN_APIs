CMB_52 PDF check (combined invoice step 3.2). SAC400 ONLY: it makes and removes a test invoice.

Needs: CMB_45 on SAC400, and pdftotext on the PATH (Git for Windows has it in /mingw64/bin).
SAC400 must be in its normal state: switch CombineInvoices 'false', WN00003 KeepInvoicesSeparate 0, 592's row 2 InvoiceId NULL,
1Bill off at location 1 and on at location 2. Otherwise it refuses to run.

1. Export the code from before step 3.2 and make the PDFs of two ordinary invoices with it:
     git -C E:/WN_APIs archive c66a379 WorkNest.API WorkNest.Application WorkNest.Infrastructure WorkNest.Domain WorkNest.Common nuget.config | tar -x -C <old folder>
     dotnet run --project render_old/render_old.csproj -p:OldTree=<old folder> -- E:/WN_APIs/WorkNest.API/appsettings.Development.json <pdf folder> 599 86
2. Run the check, with the same PDF folder:
     dotnet run --project harness30.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json <pdf folder>

What it checks:
  O  Ordinary invoices 599 and 86: no sections, one row per line, the e-mail retry path gives the same lines, and the PDF text is the
     same as the old code's, line for line.
  A  The April combined invoice of 592 + 598 (download path): a section per booking (#592 Office 345, #598 Office 343, April 2027),
     every line under its booking, subtotals 315,000 and 875,000, one total 1,190,000.
  B  The e-mail retry path (InvoiceDeliveryRetryService): the same sections, lines, table and total.
  C  1Bill: no 1Bill line at its own location (1, off); with the invoice at location 2 (on) the line prints; with location 2 switched
     off it goes. Sections and total the same each time.
  Then: everything restored (switch, 592's row, location 2's switch, the content stamps of 599 and 86), no new row in any table.

The PDF text names the customer, so it is never printed. Masked copies to look at stay in the PDF folder (eye_*.pdf); every unmasked
PDF is deleted at the end.

Result on SAC400, 15 Dec 2026: ALL PASS 52/52.
Found on the way: the e-mail retry path threw on every invoice (it read columns PriceExclVat / VatAmount that the PDF procedure does
not return), so retried e-mails went without their PDF. It now reads the lines as the download path does.
