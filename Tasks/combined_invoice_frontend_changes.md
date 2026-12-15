# Combined invoices: API changes for the front ends

**For:** the staff site (CMS) and customer app developers.
**Branch:** `feature/combined-invoice` (not merged yet). **Date:** 15 Dec 2026.

## What the feature is

A customer with two or more running bookings at one location can get **one monthly invoice** for all of them. That invoice has one number, for example `INV-REC-C592-20270401`. Each booking stays separate in every other way: its own number, agreement, deposit, dates and end.

- **Off by default.** Turning it on is a super admin setting (see 1).
- **Per customer opt-out.** Staff can keep one customer's invoices separate (see 2).
- **What is listed below:**
  - every change is **additive**: new fields, new endpoints, or new text in an existing field;
  - nothing was removed or renamed;
  - while the switch is off, every answer is the same as before, apart from the new fields with their "not combined" values.

JSON is camelCase, including dictionary-based answers.

**How to tell a combined invoice apart:** it lists two or more booking numbers (`bookingNumbers` contains a comma, or `bookings` has 2+ entries). Its header `bookingId` is the **first** booking only, so never use `bookingId` alone to decide which bookings an invoice covers.

---

## 1. Switch (staff site, super admin)

`GET api/admin/billing-settings` (new) returns:

| Field | Type | Meaning |
|---|---|---|
| `combineInvoices` | bool | The switch is on. |
| `combineInvoicesFound` | bool | The setting row exists. When false, the database scripts are missing. |
| `combineInvoicesReady` | bool | Every database script it needs has run. Turning the switch on is refused until this is true. |
| (others) | | Every other billing setting, read only. |

`PUT api/admin/billing-settings/combine-invoices` (new) takes `{ "enabled": true | false }`.

| Response | When |
|---|---|
| 200 | Saved. The message says it applies from the next bill and that invoices already made do not change. |
| 409 | Turning on while `combineInvoicesReady` is false. |
| 503 | The setting row is missing. |

**Suggested UI:** a toggle next to Approval Settings, disabled with a hint while `combineInvoicesReady` is false.

## 2. Customer option (staff site)

| Endpoint | Change |
|---|---|
| `GET api/customer/{id}` | New `keepInvoicesSeparate` (bool). |
| `PUT api/customer/{id}` | Accepts `keepInvoicesSeparate` (bool or null; null = unchanged). |

- Only staff who may edit customer details can change it (super admin, sales executive).
- On a database without the scripts, a real change is refused with a message, and nothing is saved.
- **Suggested UI:** a checkbox "Keep this customer's invoices separate" on the customer form.

## 3. When a booking is made (staff site)

These fields are on the two calls that make the booking: `POST api/agreements/{id}/sign` (signed date plus the signed copy) and `POST api/agreements/{id}/mark-signed`. `upload-signed` only stores the PDF, makes no booking and does not return them. They sit next to `data` and `message` and are worked out once the booking exists. The same fields are on `GET api/booking/{id}` for staff, worked out when read.

| Field | Type | Present when |
|---|---|---|
| `combinedWith` | int[] | The booking's monthly invoice will be combined with these bookings. |
| `combinedFrom` | date | With `combinedWith`: the first combined month. |
| `notCombinedReason` | string | It will not be combined, with the reason(s), for example "The customer's invoices are kept separate." |
| `combinedInvoiceMessage` | string | Always (once the scripts have run). One sentence for staff, for example "will be combined with #598 from April 2027". |

- The fields are **left out entirely** for customers, and before the scripts have run.
- **Suggested UI:** show `combinedInvoiceMessage` as an info line after signing and on the booking page.

## 4. The two invoice buttons (staff site)

Affects `POST api/booking/{bookingId}/generate-recurring-invoice` and `POST api/booking/{bookingId}/generate-next-invoice`.

When the booking combines, these buttons bill **every** booking of the pair as one invoice. The answer has the usual fields plus:

| Field | Value |
|---|---|
| `isCombined` | `true` |
| `combinedBookingIds` | for example `[592, 598]` |
| `approvalStatus` | Always `PendingApproval`. A combined invoice is never auto-approved or e-mailed by the buttons, even with AutoApproveAndSend. |
| `emailSent` | `false` |
| message | Names the invoice and its bookings and says it waits for approval. |

- A **409** means another bill for these bookings is in progress. Try again shortly.
- **Suggested UI:** show the message; do not say "sent" for a combined invoice.

## 5. Invoice lists and search (staff site)

New column `bookingNumbers` (string, for example `"592, 598"`). It holds the invoice's own booking number on an ordinary invoice, and null without a booking. It is on:

- the Invoices page lists (`api/invoice` and its filtered variant);
- the approval queue `GET api/invoice/approval-queue`;
- the fee-receipt invoice picker `GET api/fee-receipts/unpaid-invoices` (DTO field `bookingNumbers`).

**Search:** a search that is only a booking number (`592` or `#592`, no leading zero) now also finds every invoice billing that booking, including combined ones. Every other search is unchanged.

**Suggested UI:** show `bookingNumbers` instead of `bookingId` in invoice tables.

## 6. Invoice detail (staff site)

`GET api/invoice/{id}` adds `bookings` **only for a combined invoice**. The key is absent otherwise.

```json
"bookings": [
  { "bookingId": 592, "spaceName": "Office 345", "periodStart": "2027-04-01T00:00:00", "periodEnd": "2027-04-30T00:00:00",
    "rent": 300000.00, "discount": 0.00, "offerDiscount": 0.00, "offerName": null, "tax": 0.00, "total": 315000.00 },
  { "bookingId": 598, "spaceName": "Office 343", "...": "...", "offerDiscount": 50000.00, "offerName": "Summer offer", "total": 875000.00 }
]
```

- **Offer fields:** when the invoice has no offer record of its own, `offerName` and `offerDiscountAmount` are the bookings' offers added up, with names joined by ", ". `offerId` then stays null.
- **Same rule in the approval queue:** rows of a combined invoice get the same `offerName` and `offerDiscountAmount`.

**Suggested UI:** on a combined invoice, show a small table of `bookings` (space, period, total, offer) under the lines.

## 7. Booking pages, lists and dashboards (staff site)

No new fields. The **values** change for bookings on a combined invoice: each booking shows its own **share**, never the whole invoice.

- **Booking summary, billing summary and bookings lists:** invoiced, paid and outstanding amounts are per booking.
- **How a payment is split:** a payment on a combined invoice counts for each booking in proportion to its share. For example, 595,000 paid on 315,000 + 875,000 shows 157,500 and 437,500.
- **CEO discounts (`api/ceo/discounts`, `.../records/invoices`):** a combined invoice with a discount gives one row per booking, under that booking's room, and is counted once in the totals.

Nothing to build, but expect the same invoice number on two booking pages, each with its own amount.

## 8. Customer app

**My bills, `GET api/invoice/my`:** a combined invoice is **one** bill.

| Field | Value on a combined invoice |
|---|---|
| `isCombined` | `true` (false on every other bill) |
| `bookingIds` | for example `[592, 598]` (null on every other bill) |
| `spaceName` | `"Office 345 (#592), Office 343 (#598)"` |
| `total`, `paid`, `balance` | The **whole** invoice: the customer pays it once. |
| `accessSuspended` | `true` if any booking on it is suspended for this invoice. |

`bookingId` is still the first booking. Its bookings never get a separate challan bill.

**My bookings, `GET api/booking/my`:** if a booking's door access is suspended for a combined invoice, `accessSuspendedReason` names every booking it covers. For example: "Door access to this space is suspended because invoice INV-REC-C592-20270401, which covers Office 345 (#592), Office 343 (#598), is unpaid …". `accessSuspendedInvoiceId` points at the combined invoice.

**Suggested UI:**
- show `spaceName` as is;
- when `isCombined`, add a "Covers bookings #592, #598" line;
- pay / open PDF work as for any invoice.

## 9. PDF and e-mail (no front-end work)

**Invoice PDF:**
- one section per booking: a heading, its lines, its offer (if any) and its subtotal;
- then the one total.

**Invoice e-mail:** names every space with its booking number.

---

## Checklist

| # | Where | Who | Change |
|---|---|---|---|
| 1 | Billing settings | Staff, super admin | New toggle page (`api/admin/billing-settings`). |
| 2 | Customer form | Staff | `keepInvoicesSeparate` checkbox. |
| 3 | After signing; booking page | Staff | Show `combinedInvoiceMessage`. |
| 4 | Invoice buttons | Staff | Handle `isCombined` and `combinedBookingIds`; never say "sent". |
| 5 | Invoice tables, approval queue, fee-receipt picker | Staff | Show `bookingNumbers`. |
| 6 | Invoice detail | Staff | Show `bookings` when present. |
| 7 | Booking pages | Staff | Nothing to build; amounts are per booking. |
| 8 | My bills, my bookings | Customer app | `isCombined`, `bookingIds`, combined `spaceName`; the notice text. |
