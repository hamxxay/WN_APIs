# One source for accounts and locations: plan

**Goal:** every ledger account and every location is saved in one place and read from one place, by every stored procedure and by the API.
**Status:** plan only. Nothing has been changed in the database or the code.
**Measured on:** SAC400, 31 December 2026, read only. Live was not checked; phase 0 does that.
**"Accounts" here means** the ledger accounts (`AccountsCOA` ids): receivable, rent, services income, sales tax, security deposit, withholding tax, other income, cash and bank.

---

## 1. What is wrong today

### Accounts

The same five accounts are kept as settings in four tables: `WN_SpaceTypes`, `WN_Spaces`, `WN_SpaceConfig` and `WN_ChargeTypeAccountMapping`. `WN_Spaces` has the deposit account twice (`SecurityReceivedId` and the misspelled `SecurityRecivedId`), and `WN_SpacePricing` has its own rent and deposit accounts.

| # | Finding | Effect |
|---|---|---|
| A1 | Procedures read the four tables in different orders. `WN_Invoices_Insert`: type, space, caller, mapping. `WN_Bookings_Insert`: space, type, space config, mapping. | For 102 of 371 bookings the receivable saved on the booking is not the one the invoice rule gives. Rent differs for 63, sales tax for 102, deposit for 102, services for 40. |
| A2 | `WN_UpdateInvoiceBreakdown` can replace the accounts on an invoice after its voucher is posted. The API sends it the booking's copies. | 16 of 71 posted invoices show a receivable that their own voucher never debited. This procedure is the likely cause; phase 1 confirms it. |
| A3 | `WN_FeeReceipts_PostVoucher` works the receivable out again from today's settings and uses the invoice only last. | Of 10 receipts whose invoice also has a voucher, 2 credit a different receivable from the one the invoice debited. |
| A4 | `WN_Bookings_Insert`, `WN_Bookings_UpdateSecurityDeposit` and `WN_Quotations_ConvertToBooking` read the mapping without a location. | They can pick another location's account. |
| A5 | Saving a space type overwrites the account mapping of the whole location. | The last space type saved decides the location's accounts. |
| A6 | `WN_AmountFields_UpdateAccount` has no location. | An update changes every location. An insert fails, because `LocationId` is required. |
| A7 | Accounts are written into the code: 2852, 2853, 2854, 2855 and 76 in `WN_GetBookingInvoiceDetails` and `WN_Invoice_ResolveAccounts`; 2852 in `WN_Invoice_CreateRecurring` and `RentScheduleInvoicing.cs`. | On SAC400, 2852 is "Cash in hand", 2853 to 2855 are HBL bank accounts, and 76 is "Security deposit Abbotabad". |
| A8 | Some accounts are guessed by name. `WN_NoticeSettlement_Save` takes the first account containing "Income". `WN_TransferPendingPayments_Confirm` takes the first containing "Bank", otherwise the company's first account of any kind. `WN_FeeReceipts_Insert` guesses cash or bank when none is chosen. | Money can be posted to an unrelated account with no error. |
| A9 | `WN_TransferPendingPayments_Confirm` reads one mapping row without saying which charge type. | The deposit account is on another row, so it can be empty. That ledger line is then skipped and the voucher does not balance. |
| A10 | The "Rent Account" field on the Spaces screen is not saved: neither `WN_Spaces_Insert` nor `WN_Spaces_Update` has a parameter for it. | The user thinks it was saved. |

### Locations

| # | Finding | Effect |
|---|---|---|
| L1 | `WN_Invoices_Insert` works out the location but does not save it on the invoice. | 48 of 421 invoices have no location, including 28 of the 29 made in December. |
| L2 | 38 procedures work a location out from several columns, most of them for invoices, because of L1. For an invoice alone there are 8 different orders of invoice, custom invoice, space and user. | Two screens can place the same invoice at different locations. |
| L3 | 18 procedures fall back to the customer's user location. It decides no invoice on SAC400. | It can be removed safely once L1 is fixed. |
| L4 | `WN_GetInvoicesList` and `WN_Invoices_GetApprovalQueue` filter with "invoice OR space OR user location". | An invoice also appears at the user's location. 9 invoices have a user location that differs from the invoice's. |
| L5 | Default companies: `WN_CustomersVendors_SyncOnInvoice` uses 486 (I-8), `WN_FeeReceipts_PostVoucher` uses the first company when it finds none, and `WN_SpaceTypes_Insert` uses location 1. | A missing location is hidden instead of reported. |
| L6 | `WN_Spaces_Update` changes a space's location without checking its floor and type. | No mismatch today (0 of 164 spaces), but nothing prevents one. |
| L7 | A staff member's locations are in both `WN_Users.LocationId` and `WN_UserLocations`. | Every reader has to combine the two. |

---

## 2. The target

### One source for each value

| Value | The one source | Stops being a source |
|---|---|---|
| Receivable, rent, services, sales tax, deposit account | **`WN_LocationAccounts`** (new) | Account columns on `WN_SpaceTypes`, `WN_Spaces`, `WN_SpaceConfig`, `WN_SpacePricing`; `WN_ChargeTypeAccountMapping` |
| Withholding tax, other income, default cash and default bank account | **`WN_LocationAccounts`** | `WN_WHTaxRate.WHAccountId` (the table keeps the rate), the mapping, name searches |
| Accounts of an invoice already made | **The invoice itself**, equal to its voucher | Today's settings, the booking's copies |
| Location of a space | **`WN_Spaces.LocationId`** | Floor and type, which must match it |
| Location of a booking | **Its space** | User location |
| Location of an invoice | **`WN_Invoices.LocationId`**, saved when it is made | Every `COALESCE` over space and user |
| Company and branch | **`WN_Locations`** | 486, "first company" |
| Location of a door machine | **`WN_HIK_Devices.LocationId`** | The `Location` text |
| Locations of a staff member | **`WN_UserLocations`**, with a "primary" mark | `WN_Users.LocationId` |

An invoice keeps its own location and accounts because they are a record of what was posted. Moving a booking or changing a setting must not change old invoices.

### New objects (three)

1. **Table `WN_LocationAccounts`**: `LocationId`, `SpaceTypeId` (empty = the location's default), `HeadCode`, `AccountId`, `UpdatedBy`, `UpdatedOn`.
   - One row per value: unique on location, space type and head.
   - Foreign keys to `WN_Locations`, `WN_SpaceTypes` and `AccountsCOA`. No account column has one today.
   - Heads: `AR`, `Rent`, `Services`, `SalesTax`, `Security`, `WHT`, `OtherIncome`, `Cash`, `Bank`. The last four exist only at location level.
2. **Function `WN_Accounts_For(@LocationId, @SpaceTypeId)`**: the only reader. It returns one row with the nine accounts: the space type's own, otherwise the location's default. An account that is not set comes back empty.
3. **Procedure `WN_LocationAccounts_Save`**: the only writer. It checks that the account exists and is active, and that the space type belongs to the location.

**Why a new table:** `WN_SpaceTypes` cannot hold accounts for invoices without a space (custom invoices, opening balances) or the cash, bank and withholding accounts. `WN_ChargeTypeAccountMapping` has no space type, and I-8 uses different accounts per type.

### Rules for every procedure

1. Settings are read once, when a document is first posted. Receipts, voids, deposit adjustments and settlements then use the accounts on the invoice.
2. A required account or location that is missing stops the action with a clear message. No default number, no search by name.
3. No procedure reads an account column of another settings table, and none works out an invoice's location.

---

## 3. Phases

Each phase can go live on its own. Scripts go in `Database/SingleSource/` as `SRC_NN_*.txt`, each with an undo script.

### Phase 0: check and decide

- `SRC_00_check.txt`, read only, for SAC400 and live. It lists every finding above with counts and shows the accounts per location and space type under each of today's rules.
- The owner answers the questions in section 5.

### Phase 1: stop new wrong data (no new table)

| Script | Change | Fixes |
|---|---|---|
| `SRC_01` | `WN_Invoices_Insert` saves the location it already works out. | L1 |
| `SRC_02` | Fill the 47 invoices whose space gives the location. The remaining one, `INV-BK-194` (id 37), has no space and is decided by hand. | L1 |
| `SRC_03` | `WN_UpdateInvoiceBreakdown` no longer changes the accounts of an invoice that has a voucher. | A2 |
| `SRC_04` | Correct the receivable shown on the 16 invoices, taken from their own voucher. Ledger entries are not touched. | A2 |
| `SRC_05` | `WN_FeeReceipts_PostVoucher` uses the invoice's receivable first. Run after `SRC_04`. | A3 |

### Phase 2: build the one source for accounts

- `SRC_10`: the table, the function and the save procedure.
- `SRC_11`: fill the table with what invoices post to **today** (type, then space, then mapping), so that nothing changes for invoices.
- Where spaces of one type differ, the script stops and lists them. Known case: at I-8, one Co-Working space has services income 1978 and the other 69 have 2860.
- `SRC_12`: `WN_SpaceTypes_Insert` and `_Update` save through `WN_LocationAccounts_Save`. The Space Types screen stays as it is. Until phase 5 they also fill the old columns, for procedures not moved yet.
- `SRC_12` also stops a space type from overwriting the location's defaults (A5), and gives `WN_AmountFields_UpdateAccount` a location (A6).

### Phase 3: move every reader of accounts

| Wave | Procedures |
|---|---|
| 3a. Invoices | `WN_Invoice_ResolveAccounts` first: it becomes a thin layer over the new function, so the combined invoice procedures follow. Then `WN_Invoices_Insert`, `WN_Invoice_CreateRecurring`, `WN_GetBookingInvoiceDetails`, `WN_CustomInvoice_Insert`, `WN_CustomInvoice_GetLedgerDefaults`, `WN_Combine_GetCandidates`, `WN_Combine_GetPreviewRows` |
| 3b. Money received and returned | `WN_FeeReceipts_Insert`, `WN_FeeReceipts_PostVoucher`, `WN_SDA_Request_Decide`, `WN_NoticeSettlement_Save`, `WN_TransferPendingPayments_Confirm`, `WN_CustomerOpeningEntries_Post` |
| 3c. Bookings | `WN_Bookings_Insert`, `WN_Bookings_InsertDayPass`, `WN_Bookings_InsertFreeMeetingRoom`, `WN_Bookings_UpdateSecurityDeposit`, `WN_Quotations_ConvertToBooking` |
| 3d. Setup | `WN_SpaceConfig_Insert`, `_Update` and `_GenerateSpaces` stop saving accounts; `WN_AmountFields_GetList` reads the new table |
| 3e. API | `RentScheduleInvoicing.cs`, `CombinedInvoicing.cs` and `InvoiceController.cs` stop sending accounts and lose the 2852 default |
| 3f. CMS | Remove the account fields from Space Config and Spaces. Add one screen for a location's default accounts. |

Run order on live: the procedures first, then the API, then the CMS.

### Phase 4: move every reader of locations

- 4a. Invoice, receipt and payment lists, the approval queue, 1Bill, statements and dashboards use `WN_Invoices.LocationId` only (L2, L3, L4).
- 4b. Company and branch come from `WN_Locations`. Remove 486, "first company" and the default location 1 (L5).
- 4c. `WN_Spaces_Insert` and `_Update` refuse a floor or type of another location (L6).
- 4d. The three door machine procedures that filter on the `Location` text use `LocationId`.
- 4e. Make `WN_Invoices.LocationId` required. Only after a check shows no empty rows and no new ones.
- 4f. Staff locations (L7) last, because sign-in and permissions depend on them.

### Phase 5: remove the old copies

Only after live has run one full billing month with no differences.

- Stop filling the old columns, then search the database and the C# code to prove nothing reads them.
- Take a backup, then drop the old account columns and `WN_ChargeTypeAccountMapping`. **This cannot be undone without the backup and needs the owner's separate approval.**
- Add a check that fails when a procedure reads an old column, contains a fixed account number, or searches `AccountsCOA` by name to post money.

---

## 4. How each step is proven

- **Same result:** the existing harness (`Database/Optimization/OPT_00_equivalence_harness`) runs the old and new procedure on the same inputs and rolls both back.
- **Same ledger:** for each posting procedure, compare voucher lines by account, debit and credit. Every difference must be on a list the owner approved.
- **Balanced:** every voucher posted in the tests has equal debits and credits.
- **Missing setup:** with an account removed, the action stops with a clear message and saves nothing.
- **After each live script:** run `SRC_00_check` again. Its counts must fall and never rise.

**Order with other scripts:** `RND_01` and `TRF_05` are not on live yet. `RND_01` changes `WN_Invoices_Insert`, `WN_UpdateInvoiceBreakdown`, `WN_CustomInvoice_Insert` and `WN_NoticeSettlement_Save`; both change `WN_TransferRequest_FinalizeInternal`. Run them on live before any `SRC` script. The `SRC` scripts check for them first and stop if they are missing.

---

## 5. Decisions needed from the owner

1. **Accounts per space type or per location?** Recommended: per space type, with a location default. That is how invoices post today.
2. **The correct accounts for each live location, from the accountant.** The SAC400 ones look like test values: receivables include "HBL" and "AUDIT FEE", and one rent account is "GLASS WORK".
3. **Receipts already posted to a different receivable** (2 on SAC400, live unknown). Recommended: leave the entries as they are and let the accountant decide on a correcting voucher.
