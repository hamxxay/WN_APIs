CMB_53 e-mail check (combined invoice step 3.3). SAC400 ONLY: it makes and removes a test invoice and one delivery-queue row.
NO E-MAIL IS SENT: the e-mail and 1Bill services are fakes that record the call (the 1Bill fake never calls EzPay).

Needs: CMB_45 on SAC400. SAC400 in its normal state (switch 'false', WN00003 KeepInvoicesSeparate 0, 592's row 2 InvoiceId NULL) and
no Pending row in dbo.WN_InvoiceDeliveryQueue (the retry loop claims every due row). Otherwise it refuses to run.

Run:  dotnet run --project harness31.csproj -- E:/WN_APIs/WorkNest.API/appsettings.Development.json

What it checks:
  O  Ordinary invoice 599, the send path (InvoiceController.SendInvoiceEmailCoreAsync: approve, send, auto-send): the space name
     the e-mail procedure gives, as before, and the PDF attached.
  A  The April combined invoice of 592 + 598, the send path: "Office 345 (#592), Office 343 (#598)", number, total, PDF attached,
     nothing queued.
  B  The same invoice through the real retry loop (InvoiceDeliveryRetryService), one queue row with an address at example.invalid:
     the same label, the PDF attached, the row ends Sent.
  Then: everything removed or restored, the delivery queue as before, no new row in any table.

Result on SAC400, 15 Dec 2026: ALL PASS 33/33.
