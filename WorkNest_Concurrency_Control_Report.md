# WorkNest Concurrency Control Report

**Subject:** how WorkNest handles concurrent bookings and prevents double bookings
**Date of investigation:** 30 December 2026
**Method:** read-only review of source code, plus read-only queries against the test database

### Scope and evidence rules

| Item | Status |
|---|---|
| API source code (this repository, commit `9907cfc`) | Read |
| Test database: metadata, indexes, procedure definitions, `SELECT` checks, estimated query plans | Read |
| Angular, main website and React Native client code | Read, booking calls only |
| **Live database** | **Not inspected.** Procedures on live may differ from this report |
| **Production IIS configuration** (number of servers, worker processes) | **Not known** |
| Concurrency or load tests | **None run.** No performance figure in this report is measured |

Labels used:

- **Verified**: read directly in code, in a deployed procedure, or in a query result.
- **Inferred**: follows from verified facts and documented SQL Server behaviour, but was not observed happening.
- **Recommended**: does not exist today.

Line numbers for SQL refer to the repository script when its body matches the deployed procedure (compared with comments and whitespace removed). Where no matching script was found, the reference is marked "deployed text".

---

## 1. Executive Summary

**Overall verdict: partially protected.**

The main booking path is well designed. Every normal way of creating a booking ends in one stored procedure, `WN_Bookings_Insert`. It locks the space's booking range, checks for an overlap, and inserts, all in one database transaction on one connection. Because the lock lives in SQL Server, it works across any number of API processes or servers that share the database. Two people booking the same space for the whole day at the same instant cannot both succeed.

The guarantee is only as good as the overlap rule and the side paths around it. Five gaps were found:

| # | Gap | Needs a race? | Severity |
|---|---|---|---|
| G1 | **Shift text mismatch.** Admin bookings are stored with shift `24/7`, but the overlap rule recognises only `24_7`. A later morning or evening booking does not see them. In the test database, 27 of 39 active bookings are invisible to a morning request. | **No** | High |
| G2 | **Branch transfer has no transaction.** The procedures use lock hints, but nothing holds the locks between the check and the insert. | Yes | High |
| G3 | **A No Show booking can be made active again** without an overlap check, after its space has been given to someone else. | **No** | High |
| G4 | **Same-branch space transfer** checks extra rooms of multi-room bookings only before its transaction, not under the lock. | Yes | Medium |
| G5 | **The challan number check scans and locks the whole bookings table**, because `ChallanNumber` has no index. This is safe, but it makes bookings of unrelated spaces wait for each other and creates a deadlock risk. There is no retry. | n/a | Medium |

No overlapping active bookings existed in the test database when checked (0 rows). The gaps are therefore proven from the logic, not from an actual double booking.

---

## 2. System Architecture

```mermaid
flowchart LR
    A[Angular CMS and portal] --> API
    W[Main website] --> API
    M[React Native app] --> API
    P[Payment provider callback] --> API
    subgraph IIS
        API[ASP.NET Core Web API<br/>controllers, services, repositories]
        BG[Background services<br/>same process]
    end
    API --> DB[(SQL Server<br/>procedures, locks, indexes)]
    BG --> DB
```

| Layer | Verified facts |
|---|---|
| Hosting | IIS, in-process hosting (`web.config`). No web-garden setting in the repository |
| Data access | ADO.NET (`Microsoft.Data.SqlClient`) calling stored procedures. `DbRepository.cs` holds most booking calls |
| Database | SQL Server 2019 (15.0), compatibility level 130 |
| Isolation settings | `READ_COMMITTED_SNAPSHOT` **off**, snapshot isolation **off**. The default is therefore locking READ COMMITTED |
| Durability | Delayed durability disabled, full recovery model |
| Background work | Hosted services registered at `WorkNest.API/Program.cs:406-439`, inside the API process |

**Classification.** WorkNest is a client-server application with one central relational database. It is not a distributed database: there is no replication, sharding, consensus or distributed transaction in the booking path. If several API servers run, it becomes a set of stateless application servers sharing one database.

### Main tables

| Table | Role |
|---|---|
| `WN_Bookings` | One row per booking: `SpaceId`, `StartOn`, `EndOn`, `BookingStatusId`, `ShiftType` |
| `WN_BookingDetails` | Detail rows, including the extra rooms of a multi-room booking |
| `WN_Spaces`, `WN_SpaceTypes`, `WN_SpaceCategories` | The bookable resources and their types |
| `WN_BookingRooms` (function) | Lists every room each booking holds, with dates |
| `WN_BookingMeetingRoomEntitlements`, `WN_MeetingRoomUsageLogs` | Complimentary meeting room minutes |
| `WN_Invoices`, `WN_Challans`, `WN_Payments`, `WN_OneBill_Payments`, `WN_FeeReceipts` | Billing and payment |

A booking **holds its space** when its status is in `(1, 2, 5, 33)`. In the status table, 5 is Pending and 33 is Confirmed (1 and 2 are older values that no longer exist there). Rejected (3), NoShow (6), Cancelled (86), Transferred (87) and Ended (88) release it.

---

## 3. The Double Booking Problem

A naive booking does two steps:

1. Check: is the space free?
2. Act: insert the booking.

If two requests both finish step 1 before either does step 2, both see a free space and both insert. This is a **race condition** of the kind called **time-of-check to time-of-use (TOCTOU)**: the answer was true when checked and false when used.

An availability check alone never solves this. The check and the insert must form one unit that other requests cannot enter for the same space.

Two bookings of one space overlap when:

```
newStart < existingEnd  AND  newEnd > existingStart
```

The comparison is strict, so 10:00-11:00 and 11:00-12:00 do not overlap.

**A unique constraint cannot do this job here.** SQL Server has no built-in constraint for "no two date ranges may overlap", and a unique index only rejects equal values. `WN_Bookings` has an index on `(SpaceId, StartOn, EndOn)`, but it is not unique, and no constraint prevents overlaps. Prevention therefore depends entirely on every writer following the same locking procedure.

---

## 4. Existing Booking Workflow

### 4.1 Entry points

| Action | Endpoint or trigger | Database procedure |
|---|---|---|
| Customer books a chosen space | `POST api/booking` (`BookingController.cs:297`) | `WN_Bookings_Insert` |
| Customer books, system picks the space | `POST api/booking/smart` (`:312`) | `WN_Bookings_InsertSmart`, then `WN_Bookings_Insert` |
| Staff create a booking | `POST api/booking/create-admin` (`:275`) | `WN_Bookings_Insert` |
| Quotation becomes a booking | Agreement marked signed (`AgreementService.cs:723`). The direct convert endpoint is disabled | `WN_Quotations_ConvertToBooking`, then `WN_Bookings_Insert` |
| Free meeting room | `MeetingRoomController.cs:39` | `WN_Bookings_InsertFreeMeetingRoom` |
| Day pass | `DayPassController.cs:58` | Lock procedures plus inserts in one C# transaction |
| Change dates | `BookingController.cs:330` | `WN_Bookings_Update` |
| Extend | `BookingController.cs:353` | `WN_Bookings_Extend` |
| Reassign space | `BookingController.cs:471` | `WN_Bookings_Reassign` |
| Change status | `BookingController.cs:403` | `WN_Bookings_UpdateStatus` |
| Cancel | `BookingController.cs:371` | `WN_Bookings_Cancel`, then `WN_Bookings_UpdateStatus` |
| Transfer space, same branch | `TransferController.cs:154` | `WN_Booking_TransferSpace` or `WN_BookingRoom_Transfer` |
| Transfer to another branch | `TransferController.cs:244`, `:291` | `WN_TransferRequest_AcceptWithSpace`, `_ResolveMatch`, `_FinalizeInternal` |
| End booking or room, and undo | `BookingEndRepository.cs`, `BookingRoomEndRepository.cs` | `WN_BookingEnds_*`, `WN_SpaceHold_*` |
| Change the customer on a booking | Booking customer change controller | `WN_BookingCustomerChange_Run` |
| Auto-confirm paid bookings | Every 5 minutes, `BookingAutoConfirmService` | `WN_Bookings_UpdateStatus` |

Two older procedures, `WN_Booking_Create` and `WN_CreateBookingWithAutoAssignment`, still exist in the database. No C# caller was found. They lock only `WN_Spaces`, not the booking range, so they would be unsafe if used again.

### 4.2 Client behaviour

- **Mobile** blocks a second tap with a synchronous flag (`BookingConfirmScreen.tsx`, `submittingRef`). It waits 60 seconds for the smart booking call. If the result is unknown, it looks in My Bookings before suggesting a retry.
- **Angular** posts directly through `booking.service.ts`. It sends no idempotency key.
- Client protections improve the experience. They are **not** a safety mechanism, because a second device or client bypasses them.

---

## 5. Implemented Concurrency Control Mechanisms

### 5.1 Summary table

| Mechanism | Implemented | Evidence | Purpose | Limitations |
|---|---|---|---|---|
| UPDLOCK | Yes | `MRQ_06_bookings_insert.txt:64` | Make competing checks conflict | Useless if not inside a transaction (G2) |
| HOLDLOCK | Yes | Same line | Hold key-range locks until commit | Same |
| SERIALIZABLE isolation | Per statement only, through HOLDLOCK | Same line | Prevent phantom bookings | No whole transaction runs as SERIALIZABLE in the paths read |
| READ COMMITTED isolation | Yes, default | RCSI off, checked in metadata | Baseline | Does not stop TOCTOU by itself |
| Row-level locking | Yes | `MRQ_13_bookings_reassign.txt:28` | One change at a time per booking | Can escalate to a table lock |
| Key-range locking | Yes | HOLDLOCK plus index seek in the estimated plan | Protect "no booking here yet" | Depends on the query plan; can block a neighbouring space |
| Pessimistic control | Yes, the main strategy | All procedures above | Wait, then re-check | Waiting under contention |
| Optimistic control | No | No `rowversion` on `WN_Bookings` | n/a | Two staff edits: last one wins |
| Database transactions | Yes, most paths | `DbRepository.cs:1350`, `MRQ_06:52` | All or nothing | Missing in branch transfer |
| Atomic operations | Partly | Conditional updates, for example `WHERE Id AND IsFree = 1` | Single-statement safety | Only for simple state changes |
| Unique constraints | Yes, but none for overlaps | See 5.7 | Block exact duplicates | Cannot detect overlapping ranges |
| Application-level locking | Yes, one place | `AgreementService.cs:719` | One conversion per quotation | One process only |
| Database application locks | Yes | `SQLMOVE_12_day_pass.sql:126` | Day pass, invoices, room capacity | Only work if every writer uses the same name |
| Idempotency | Partial | Smart guard, OneBill duplicate check | Absorb repeats | No idempotency key on any booking endpoint |
| Deadlock handling | No specific handling | No handling of error 1205 found in C# | n/a | The victim request simply fails |
| Rollback | Yes | `XACT_ABORT ON`, CATCH blocks | No partial booking | Not in branch transfer |
| Retry | No transaction retry | No Polly or EF retry found | n/a | User must retry |
| Overlap validation | Yes | `MRQ_06:71-81` | The business rule | Shift comparison gap (G1) |
| TOCTOU protection | Yes on main paths | Lock and re-check in one transaction | Core guarantee | Absent in G2; incomplete in G4 |

### 5.2 Range lock and overlap check (the core mechanism)

**Where:** `Database/MultiRoom/MRQ_06_bookings_insert.txt:50-91`. The deployed body matches this file.

```sql
SET XACT_ABORT ON;
BEGIN TRANSACTION;
...
SELECT @SpaceLock=COUNT(*)
FROM dbo.WN_Bookings bk WITH (UPDLOCK, HOLDLOCK)
WHERE bk.SpaceId=@SpaceId
    AND bk.IsDeleted=0
    AND bk.BookingStatusId IN (1, 2, 5, 33)
    AND @StartOn < bk.EndOn
    AND @EndOn > bk.StartOn
    AND (@NormalizedShift='24_7' OR ISNULL(bk.ShiftType,'24_7')='24_7'
         OR @NormalizedShift=ISNULL(bk.ShiftType,'24_7'));

IF EXISTS (SELECT 1 FROM dbo.WN_Bookings bk
           JOIN dbo.WN_BookingRooms(NULL) br ON br.BookingId=bk.Id
           WHERE br.SpaceId=@SpaceId ... )   -- same status, date and shift rule
BEGIN
    ROLLBACK TRANSACTION;
    SELECT ... 'Space is already booked for the selected date range and shift.' AS ErrorMessage;
    RETURN;
END
```

- **How it works.** The first statement exists only to take locks; its count is not used. The second makes the decision and covers extra rooms of multi-room bookings. It runs after the lock is obtained, so it sees everything already committed.
- **Why it is required.** Without it, two requests could both pass the check.
- **Problem solved.** TOCTOU and phantom inserts for one space.
- **Limitations.** It depends on the shift rule (5.3), on all writers cooperating, and on an active transaction.
- **Multiple API instances.** Effective. The lock is in the shared database.

**Same transaction and connection?** Yes, verified. `DbRepository.InsertBookingAsync` opens one connection and one transaction (`DbRepository.cs:1347-1352`). It runs the procedure and the follow-up price update on them, and commits at line 1498. The procedure's inner `COMMIT` only lowers the nesting count, so its locks are held until the C# commit. On the smart path there is no C# transaction; the check and insert run in the procedure's own transaction.

### 5.3 The overlap rule and its shift gap (G1)

The new request's shift is normalised: `24/7`, `24_7`, `1` and blank all become `24_7`. The **stored** value is not normalised when compared. This would be harmless if stored values were always clean, but they are not:

1. The CMS sends the offering type text, such as `24/7` (`manage-base.ts:3034`).
2. `BookingService.cs:616` uses that text as the shift.
3. `WN_Bookings_Insert` normalises it correctly.
4. `DbRepository.cs:1460` then passes the **raw** text to `WN_Bookings_SetCreateBreakdown`, which overwrites the clean value.

I evaluated the rule against the active bookings in the test database:

| Stored shift | Active bookings | Seen by an all-day request | Seen by a `morning` request | Seen by a `Morning 6am to 6pm` request |
|---|---|---|---|---|
| `24/7` | 27 | 27 | **0** | **0** |
| `24_7` | 11 | 11 | 11 | 11 |
| `morning` | 1 | 1 | 1 | **0** |

**Consequence:** an office held all day as `24/7` can be sold again for a morning or evening shift. No simultaneous request is needed. The lock works; the question asked under the lock is wrong. The availability lists use the same comparison, so they show the space as free too.

The same comparison appears in the update, extend, transfer, quotation, space-hold and availability procedures. `WN_Bookings_Reassign` and the day pass range lock ignore shift, so they are not affected in this way.

### 5.4 Row locks on an existing booking

**Where:** `MRQ_13_bookings_reassign.txt:28`, `MRQ_12_bookings_update.txt:32`, `MRQ_80_bookings_extend.txt:30`, `WN_Bookings_UpdateStatus` (deployed text, 28-31).

Each procedure locks the booking row by `Id` first. A second change to the same booking waits and then reads the new state. Reassign, update and extend then take the range lock on the target space, as in 5.2. This solves lost updates between two staff members and works across instances. It gives no warning that another person changed the row since the screen was opened.

### 5.5 Application locks

| Lock | Scope | Where |
|---|---|---|
| `WN_DayPass_Space_<id>` | One day pass sale per space, 15 second wait | `SQLMOVE_12_day_pass.sql:120-126`, checked at `DayPassRepository.cs:198-203` |
| `WN_InitialInvoice_<id>`, `manual-invoice-<id>` | One invoice creation per booking | `InvoiceController.cs:1905-1945`, `:1009-1016` |
| `WN_RecurringInvoice_<id>` | One recurring invoice per booking | `RecurringInvoicer.cs:78-99` |
| `wn-rent-schedule-<id>` | Rent schedule billing | `RentScheduleInvoicing.cs:16-69` |

`sp_getapplock` is a named lock held by SQL Server, so it works across instances. One weakness: the `manual-invoice` call ignores the return code. After a 15 second timeout the code continues without the lock. The unique billing-period index (5.7) is the backstop.

### 5.6 In-process lock

**Where:** `AgreementService.cs:717-738`.

```csharp
private static readonly ConcurrentDictionary<int, SemaphoreSlim> ConvertLocks = new();
var gate = ConvertLocks.GetOrAdd(quotationId, _ => new SemaphoreSlim(1, 1));
await gate.WaitAsync();
```

This stops a double click from converting one quotation twice. It re-reads the agreement after getting the lock, which is correct. It works **only inside one process**. With two worker processes or servers, both could enter. The database range lock should then refuse the second booking for the same space and dates, but the agreement may already have been marked signed, because that happens in earlier, separate steps (lines 754-757).

### 5.7 Unique indexes used as guards

| Index | Prevents |
|---|---|
| `UX_WN_BookingEnds_Open` | Two scheduled ends for one booking. Caught at `BookingEndRepository.cs:169` |
| `UX_WN_BookingRoomEnds_Live` | Two live ends for one room |
| `UX_WN_SpaceTransferRequests_PendingBooking` | Two pending transfer requests for one booking |
| `UQ_Booking_Month` | Duplicate monthly free-room entitlement |
| `UQ_WN_Challans_ChallanNumber`, `UQ_WN_Invoices_Number` | Duplicate document numbers |
| `UQ_WN_Invoice_Booking_BillingPeriod` | Two live, non-custom invoices for the same booking and period |

These are the strongest guards in the system, because no caller can bypass them. None covers overlapping bookings.

### 5.8 Idempotency and duplicate requests

| Path | Protection | Strength |
|---|---|---|
| Smart booking | Same customer, dates, category and location within 120 seconds returns the first booking (`MRQ_07:69-103`) | Good for retries. The check is not locked, so two truly simultaneous copies could both pass and take two different seats |
| `POST api/booking` | None. A retry is refused because the space is now taken | No double booking, but the customer sees "already booked" about their own booking |
| Payment callback | Same bill, amount, date and time (or same raw body) is recognised as a repeat | Good. Based on content, not a unique key |
| Manual payment | Refuses a repeated reference, the same amount within 120 seconds, and overpayment (`CMB_73_record_payment_checks.txt:112-141`) | Good |

---

## 6. Database Locking Strategy

### 6.1 What the two hints do

- **UPDLOCK** takes *update* locks instead of shared locks. Two shared locks can coexist; two update locks on one key cannot. The second reader must wait. It also avoids the classic deadlock where two readers both try to upgrade.
- **HOLDLOCK** applies SERIALIZABLE behaviour to that table reference. It locks the *gaps between* index keys as well as the keys, and keeps the locks until the transaction ends.

Together they produce `RangeS-U` key-range locks. A conflicting insert needs a `RangeI-N` lock on the gap and must wait.

### 6.2 Does it lock the right thing?

I requested **estimated** plans, which compile a query without running it. The range-lock query uses an index seek:

```
Index Seek  IX_WN_Bookings_Space_Dates   SpaceId = @s, StartOn < @b
```

Every request for one space therefore starts at the same place in the index: the first entry of that `SpaceId`. Two requests always meet on a common key.

**Empty space.** If the space has no bookings, there is no row to lock. SQL Server locks the next key in the index, which covers the gap where the new row would go. Both requests need that same key, so the second still waits. This is what makes HOLDLOCK essential; UPDLOCK alone would lock nothing here.

**Side effect.** That next key can belong to a different space, so bookings of neighbouring empty spaces may briefly wait for each other. This is inferred.

### 6.3 The hidden wide lock (G5)

`WN_Bookings_Insert` also checks that the challan number is new (`MRQ_06:363-364`):

```sql
WHILE EXISTS (SELECT 1 FROM dbo.WN_Challans WITH (UPDLOCK, HOLDLOCK) WHERE ChallanNumber=@ChallanNum)
   OR EXISTS (SELECT 1 FROM dbo.WN_Bookings WITH (UPDLOCK, HOLDLOCK) WHERE ChallanNumber=@ChallanNum)
```

`WN_Bookings.ChallanNumber` has no index. The estimated plan is a **Clustered Index Scan** of the whole table, compared with an Index Seek for `WN_Challans`. Consequences, inferred from that plan:

- The transaction holds range locks across the entire `WN_Bookings` table until commit.
- Two bookings of **different** spaces run one after the other from this point.
- Two transactions can hold index locks the other needs, so SQL Server may choose one as a deadlock victim (error 1205).
- The cost grows as the table grows.

This does not cause double bookings. If anything it over-protects. It limits throughput and can cause avoidable failures.

---

## 7. Transaction Lifecycle

For `POST api/booking` and `create-admin`:

| Step | Where | Lock effect |
|---|---|---|
| 1. Open connection, begin transaction | `DbRepository.cs:1347-1350` | None |
| 2. Execute `WN_Bookings_Insert`; nested `BEGIN TRANSACTION` | `MRQ_06:52` | `@@TRANCOUNT` becomes 2 |
| 3. Lock-only statement | `MRQ_06:63-70` | Range locks on the space; a competitor waits here |
| 4. Overlap decision | `MRQ_06:71-91` | Refusal rolls everything back |
| 5. Prices, tax, challan number | up to `MRQ_06:370` | Wide lock from 6.3 |
| 6. Insert booking as Pending (5), challan, lines | from `MRQ_06:375` | Exclusive locks on new rows |
| 7. Procedure `COMMIT` | end of procedure | Count returns to 1; **locks still held** |
| 8. Discount, deposit and offer update | `DbRepository.cs:1450-1481` | Same transaction |
| 9. C# commit | `DbRepository.cs:1498` | Changes durable, all locks released |
| 10. Payment list entry | after line 1498 | Separate; not atomic with the booking |

**Refusal path.** The procedure's `ROLLBACK` also ends the C# transaction. SQL Server then reports error 266 (transaction count mismatch). The code expects this and returns the refusal message (`DbRepository.cs:1388-1394`).

**Smart path difference.** `WN_Bookings_InsertSmart` picks a space under a lock on `WN_Spaces`, then commits at line 181, **before** calling `WN_Bookings_Insert` at line 182. The pick is therefore not reserved. Safety comes from the re-check in the second procedure.

---

## 8. Concurrent Request Execution Example

**Scenario:** one private office is free. Users A and B request the same dates, all day, within milliseconds, through `POST api/booking`.

### 8.1 Step by step

1. **Arrival.** Both requests reach the API and run on separate threads, possibly in separate processes. Nothing in the application makes one wait.
2. **Controller.** `BookingController.Create` identifies each user and calls `CreateBookingAsync`.
3. **Transaction.** Each request opens its own connection and transaction.
4. **Lock.** One request reaches the lock statement first. Call it A. The database decides the order, not the arrival time at the API.
5. **B waits.** B's identical statement needs the same key range and is suspended by SQL Server. The wait is bounded by the command timeout.
6. **A checks and inserts.** No overlap is found. A's booking is written as Pending.
7. **A commits.** The row is durable and the locks are released.
8. **B resumes.** B obtains the lock and runs the overlap check as a **new** statement. It sees A's committed booking.
9. **B is refused.** B's transaction rolls back with "Space is already booked for the selected date range and shift."

### 8.2 Execution table

The times show order only. They are not measurements.

| Time | User A | User B | Database State | Lock Status |
|---|---|---|---|---|
| T0 | Request arrives | Request arrives | Office free | None |
| T1 | Begins transaction | Begins transaction | Office free | None |
| T2 | Runs lock statement | | Office free | A holds the space's range |
| T3 | Overlap check: free | Runs lock statement, **blocked** | Office free | A holds, B waits |
| T4 | Inserts booking (Pending) | Blocked | Row exists, uncommitted | A holds range and row locks |
| T5 | Writes discount and deposit | Blocked | Uncommitted | A holds |
| T6 | **Commits** | Unblocked | A's booking durable | A releases, B acquires |
| T7 | Receives success | Overlap check: **taken** | One booking | B holds |
| T8 | | Rolls back | One booking | None |
| T9 | HTTP 201, booking created | HTTP 201 with `isSuccessful: false` and the message | One booking | None |

**API detail.** The losing user receives **HTTP 201 Created** with `isSuccessful = false` (`BookingController.cs:304-309`). The admin endpoint returns 400 for the same case. A client that checks only the status code would treat the refusal as a success.

### 8.3 If both use smart booking

Both requests may pick the same office. The loser is refused by `WN_Bookings_Insert`. The procedure **does not try the next free office**. If two offices were free and both requests picked the first, the loser is told the space is booked although another is available. This is a lost sale, not a double booking.

### 8.4 Where the guarantee fails

The same table with one change: the office is **already held** by a booking stored as `24/7`, and User B asks for the morning shift.

| Time | User B | Result |
|---|---|---|
| T1 | Takes the range lock | Granted; no competitor |
| T2 | Checks: is `24/7` equal to `24_7` or `morning`? | No match, so the existing booking is ignored |
| T3 | Inserts and commits | **Two active bookings overlap** |

---

## 9. Sequence Diagrams

### 9.1 Protected path

```mermaid
sequenceDiagram
    autonumber
    actor A as User A
    actor B as User B
    participant API as WorkNest API
    participant DB as SQL Server

    par Same moment
        A->>API: POST api/booking
    and
        B->>API: POST api/booking
    end
    API->>DB: A: BEGIN TRAN, EXEC WN_Bookings_Insert
    API->>DB: B: BEGIN TRAN, EXEC WN_Bookings_Insert
    DB->>DB: A: range lock granted (UPDLOCK, HOLDLOCK)
    Note over DB: B requests the same range and waits
    DB->>DB: A: overlap check finds nothing
    DB->>DB: A: INSERT booking (Pending)
    DB-->>API: A: booking row
    API->>DB: A: write discount and deposit, COMMIT
    DB->>DB: A releases locks, B acquires them
    API-->>A: 201, booking created
    DB->>DB: B: overlap check finds A's booking
    DB->>DB: B: ROLLBACK
    DB-->>API: B: "Space is already booked..."
    API-->>B: 201, isSuccessful = false
```

### 9.2 Unprotected path: branch transfer (G2)

```mermaid
sequenceDiagram
    autonumber
    participant T as Transfer accept
    participant DB as SQL Server
    participant N as New booking

    T->>DB: EXEC AcceptWithSpace (no transaction)
    DB->>DB: T: lock and check space, result free
    Note over DB: Statement ends, lock is released
    N->>DB: EXEC WN_Bookings_Insert, same space
    DB->>DB: N: lock, check free, insert, commit
    DB->>DB: T: insert transferred booking
    Note over DB: Two active bookings on one space
```

---

## 10. Booking Type Analysis

### 10.1 Verdict per workflow

"Protected" refers to simultaneous requests. Every path that uses the shift comparison is also exposed to G1.

| Workflow | Verdict |
|---|---|
| Customer booking of a chosen space | **Fully protected** for all-day bookings; **partially** for shift bookings (G1) |
| Smart booking (auto-assign) | Same as above |
| Admin booking | Same as above; it is also the source of the `24/7` values |
| Quotation to booking | **Partially protected** (G1, and an in-process conversion lock) |
| Free meeting room | **Fully protected** |
| Paid hourly meeting room | Same as customer booking |
| Day pass | **Fully protected** |
| Reassign space | **Fully protected** |
| Change dates | **Partially protected** (G1) |
| Extend | **Partially protected** (G1) |
| Space transfer, same branch, single-room booking | **Partially protected** (G1, G4) |
| Move one room of a multi-room booking | **Partially protected** (G1) |
| Branch transfer | **Insufficiently protected** (G2) |
| Status change | **Insufficiently protected** for No Show to active (G3); otherwise protected |
| Cancel | **Fully protected** |
| Undo of End booking or End room | **Partially protected** (G1) |
| Payment callback (OneBill) | **Fully protected** against repeats that carry the same details |
| Invoice generation | **Fully protected** for the same booking and period, non-custom invoices |
| Any workflow on the live database | **Unable to be verified** |

### 10.2 Shared spaces

- **Monthly bookings.** Each seat is its own `WN_Spaces` row (75 shared rows in the test database, each with capacity 1). Booking a seat is the same problem as booking an office.
- **Automatic seat assignment.** The first free seat is chosen, then booked under a separate lock (section 7).
- **Last seat.** Two requests for the last seat cannot both succeed. When several seats remain, a loser may be refused unnecessarily (8.3).

### 10.3 Private offices

- **Monthly and multi-month.** The check covers the whole requested range, so a three-month booking conflicts with any one-month booking inside it.
- **Overlapping periods.** Handled by the strict interval rule.
- **Automatic assignment.** Same as shared seats.
- **Multi-room bookings.** Quotation conversion locks every room's range before checking (`MRQ_81:89-118`). The decision uses `WN_BookingRooms`, so extra rooms count as held.
- **Unpaid bookings.** A Pending booking holds its space, and its challan is valid for 7 days. I found no job that cancels unpaid Pending bookings afterwards. In the test database, 11 of 13 Pending bookings were older than 7 days. Test data may not represent live, but the space stays blocked until staff act.

### 10.4 Meeting rooms

- **Overlapping, adjacent and different-length slots** are handled by one rule. 10:00-11:00 and 10:30-11:30 conflict. 10:00-11:00 and 11:00-12:00 do not.
- **Complimentary hours.** `WN_Bookings_InsertFreeMeetingRoom` locks the monthly entitlement row, then the usage records, then the room's bookings, in one transaction (`Fix_Procedures_UseSystemTime.sql:2030-2054`). One customer on two devices cannot spend the same minutes twice.
- **Free against paid.** Both paths lock the same index range on `WN_Bookings`, so they exclude each other.
- This procedure reads only the main space of each booking, not extra rooms. That is acceptable today, because a meeting room cannot be part of a multi-room quotation (`QuotationService.cs:1070`).

### 10.5 Administrative operations

- **Reassign** locks the booking, then the new space, then re-checks. It ignores shift, so it can refuse a valid morning and evening combination. That is the safe direction.
- **Cancel** locks the booking and its invoices. It refuses if money was received. A cancelled booking cannot be reopened.
- **Extend** checks only the added period, under the lock.
- **Transfer, same branch.** The API checks extra rooms first (`TransferService.cs:96`), but the locked check inside the procedure reads only `WN_Bookings.SpaceId` (`TRF_04_transfer_split_first_month.sql:172`). A multi-room booking committed between the two is missed (G4).

**Branch transfer (G2).** None of the three procedures contains `BEGIN TRANSACTION`, and `TransferRepository.cs:756-800` opens none. The hints at `CMB_61_transfer_messages.txt:2006` are released when that statement ends. There are two effects:

1. Another booking can be saved between the check and the insert at line 2065.
2. If the process stops midway, earlier statements stay saved. The old booking can be changed without the new one existing.

A related defect: line 2058 sets the old booking to status 33 with the comment "Transferred". In the status table 33 is **Confirmed**; Transferred is 87. The old space therefore stays held after the transfer.

**Status change (G3).** `WN_Bookings_UpdateStatus` refuses to reopen Cancelled, Rejected, Ended and Transferred bookings (deployed text, line 35). NoShow is missing from that list, although a comment near line 105 says it is closed too. The sequence is:

1. Booking X is marked No Show. Its space becomes free.
2. Booking Y takes the space.
3. Staff change X back to Confirmed. No overlap check runs, and both bookings are active.

### 10.6 Payment operations

| Case | Behaviour |
|---|---|
| **Duplicate callback** | `WN_OneBill_RecordPayment` locks the rows for that bill number, finds the match, and reports a duplicate without applying the money again |
| **Two confirmations at once** | The invoice row is locked. The second waits, then sees it as paid |
| **Payment for a closed invoice** | OneBill records it for review and does not apply it. The manual path checks approval and the balance owed, but I found no check that the invoice is void |
| **Payment after the booking was cancelled** | A paid invoice does not reopen a cancelled booking |
| **Duplicate invoices** | An application lock plus the unique billing-period index. Custom invoices are excluded from the index |
| **Auto-confirm on several servers** | Every instance runs the job. Repeating the update to Confirmed is harmless |

### 10.7 Is protection consistent?

No. The design is consistent, but its application is not. Most paths follow the same pattern: lock the range, re-check, write, commit. Branch transfer has the hints without the transaction. Status change has no space check. The shift rule is copied into many procedures and shares the same flaw in each.

---

## 11. Distributed Systems Concepts

| Concept | In WorkNest |
|---|---|
| **Race condition** | Two bookings interleave between check and insert. Still possible in G2 and G4 |
| **Mutual exclusion** | The range lock admits one writer per space at a time |
| **Critical section** | From the lock statement to the commit |
| **Atomicity** | Booking, challan, lines and discount are saved together or not at all |
| **Consistency** | "No overlapping active bookings" is enforced by procedure code, not by a declared constraint |
| **Isolation** | READ COMMITTED, raised to SERIALIZABLE for the key statements |
| **Durability** | Committed bookings survive a restart, because delayed durability is off |
| **Serializability** | For one space, main-path bookings behave as if they ran one after another. The whole system does not run at that level |
| **Linearizability** | A property of single operations on one object: each appears to take effect at one instant. Main-path booking attempts on one space behave this way at commit, through a single primary database. The availability lists do not; they can be out of date when read |
| **Resource contention** | Many users for one seat, plus unintended contention on the whole table (G5) |
| **Synchronization** | Done by SQL Server's lock manager, not by the application |
| **Transaction management** | Shared between C# and procedures through nested transactions |
| **Concurrent resource allocation** | Smart booking picks first and validates second, without trying again |
| **Fault tolerance** | Limited to rollback and recovery. The database is a single point of failure as far as the repository shows |
| **Idempotency** | Partial. It uses natural keys and time windows, not client keys |
| **Data integrity** | Unique indexes, transactions and audit triggers |

### Database-level and application-level control

| | Database level | Application level |
|---|---|---|
| Examples here | Range locks, `sp_getapplock`, unique indexes | `SemaphoreSlim` in `AgreementService`, the mobile submit flag |
| Works across processes and servers | Yes | No |
| Released if the process dies | Yes, when the session ends | Yes, with the process |
| Role in WorkNest | The actual guarantee | Convenience and early refusal |

---

## 12. ACID Property Analysis

| Property | Main booking path | Weak points |
|---|---|---|
| **Atomicity** | Strong: one transaction, `XACT_ABORT ON`, rollback in CATCH | Branch transfer is not atomic. Signing an agreement and creating its booking are separate steps. The payment list entry is written after commit |
| **Consistency** | Good for equal shift values | G1 and G3 can break the no-overlap rule. `StartOn`, `EndOn` and `SpaceId` allow NULL, and no CHECK requires the end to follow the start |
| **Isolation** | Strong for one space | G2 loses isolation between statements |
| **Durability** | Strong: full recovery, no delayed durability | Depends on backups and hardware, not reviewed |

A booking with a NULL `EndOn` would never match the overlap rule. None of the 39 active test bookings has one.

---

## 13. Scalability Considerations

- **More API servers.** The main booking guarantee is unaffected. The quotation conversion lock stops working across servers. Hosted services run on every instance; most rely on database locks or repeatable updates.
- **More bookings per second.** The limit is likely to be the table-wide challan check (G5), because it makes inserts queue even for different spaces. This is a prediction from the query plan, not a measurement.
- **A larger table.** The scan becomes longer. With thousands of locks in one statement, SQL Server may escalate to a table lock.
- **Transaction length.** Locks are held through several extra round trips between API and database (section 7, step 8). Network latency adds directly to lock time.
- **Rate limiting.** The API allows 120 requests per minute for anonymous users and 600 for signed-in users. This limits bursts from one user but is not concurrency control.
- **Heavy contention for one space.** Waiting requests occupy connections. Under a large burst, some may time out rather than get a clean refusal.

---

## 14. Failure Handling

| Situation | What happens |
|---|---|
| **Several IIS worker processes** | Bookings stay safe through database locks. The conversion lock does not span processes |
| **Several servers, one database** | Same as above |
| **Two devices** | Treated as two independent requests. The client-side submit flag does not help; the database lock does |
| **API crashes before commit** | The connection closes, SQL Server rolls back, and locks are released. No partial booking on the main path |
| **API crashes after commit, before replying** | The booking exists but the user does not know |
| **Retry after a timeout, smart booking** | Within 120 seconds the original booking is returned. The mobile app also checks My Bookings |
| **Retry after a timeout, `POST api/booking`** | Refused as "already booked", possibly by the customer's own booking |
| **Connection lost mid-transaction** | Rolled back by SQL Server. If it was lost during the commit, the outcome is unknown to the API |
| **Deadlock** | SQL Server ends one transaction. The procedure's CATCH returns the error text as a refusal. Nothing retries it |
| **SQL Server restarts** | Crash recovery keeps committed bookings and removes uncommitted ones |
| **Crash during branch transfer** | **Partial changes can remain** (G2) |

Other errors go through `ExceptionMiddleware.cs`: business errors numbered 50000 and above return 400, and the rest return 500.

---

## 15. Potential Weaknesses and Limitations

Ordered by importance.

1. **G1: shift text mismatch.** Can double book with no race. Affects the most used path.
2. **G3: No Show can be reactivated** without an overlap check. No race needed.
3. **G2: branch transfer without a transaction.** Race window, and not atomic.
4. **Wrong status in branch transfer.** The old booking becomes Confirmed instead of Transferred, so the old space stays blocked.
5. **G4: same-branch transfer** misses extra rooms under the lock.
6. **G5: table-wide lock** from the unindexed challan number check, with deadlock risk and no retry.
7. **No final safety net.** No constraint or trigger rejects overlaps. One new procedure or a manual SQL insert that skips the pattern can double book.
8. **No idempotency key** on booking endpoints.
9. **Smart booking does not try another space** after losing a race.
10. **Refusals return HTTP 201** on customer endpoints.
11. **Quotation conversion** uses an in-process lock and marks the agreement signed before the booking exists.
12. **Pending bookings do not expire** by any job I found.
13. **`manual-invoice` lock result is ignored.**
14. **No automated concurrency test** was found. `CancelEndSpaceTakenTests.cs` covers the space-taken rule, not parallel requests.

---

## 16. Recommended Improvements

None of these exists today. The scripts are illustrations and have not been run.

### Priority 1: close the double booking gaps

**R1. Store and compare one shift value (G1).**
- In `DbRepository.cs:1460`, stop overwriting the normalised value: pass NULL for `@ST`.
- Correct existing rows (`24/7` to `24_7`, offering texts to `morning` or `evening`).
- Check first for overlaps that already exist on live.
- Add a CHECK constraint allowing only `24_7`, `morning` and `evening`.
- Put the normalisation in one shared function, so the rule is not copied.

**R2. Wrap branch transfer in a transaction (G2).** Begin the transaction in `AcceptWithSpace` and `ResolveMatch`, commit after `FinalizeInternal`, and roll back in CATCH. Correct the old booking's status to Transferred in the same change, after checking what reads status 33.

**R3. Close No Show (G3).** Add it to the refusal list. If staff must be able to undo it, run the same range lock and overlap check first.

**R4. Use `WN_BookingRooms` in the locked check of `WN_Booking_TransferSpace` (G4),** as `WN_Bookings_Reassign` already does.

### Priority 2: reliability

**R5. Index the challan number (G5).** This should turn the scan into a seek and narrow the lock. Confirm with the actual plan:

```sql
CREATE INDEX IX_WN_Bookings_ChallanNumber
    ON dbo.WN_Bookings (ChallanNumber) WHERE ChallanNumber IS NOT NULL;
```

**R6. Retry deadlocks.** Retry the whole transaction two or three times on error 1205, with a short random delay. The procedure currently converts the error to text, so it must also return or rethrow the error number.

**R7. Accept an idempotency key** on booking endpoints, stored under a unique index in the same transaction as the booking.

**R8. Return 409 Conflict** when the space is taken. Coordinate with the web and mobile clients, which read `isSuccessful`.

**R9. Let smart booking try the next free space** a limited number of times.

**R10. Replace the in-process conversion lock** with `sp_getapplock`, and check return codes everywhere.

### Priority 3: defence in depth

**R11. Add a database backstop.** An `AFTER INSERT, UPDATE` trigger on `WN_Bookings` could reject overlaps, but it must take the same range lock and will add cost. It should come only after R1, or it will use the same wrong rule.

**R12. Decide how long an unpaid booking holds a space,** and release it automatically.

**R13. Remove the two unused legacy booking procedures.**

---

## 17. Concurrency Testing Plan

**Nothing in this section has been executed.** All expected results are theoretical.

### 17.1 Environment and rules

- Use a dedicated SQL Server on a local or isolated machine, with a restored and anonymised copy. **Never production, and not the shared test database.**
- Disable email, WhatsApp, payment, accounting and door-access integrations.
- Match `READ_COMMITTED_SNAPSHOT` and the compatibility level to live.
- Raise the API rate limit in this environment only. Otherwise most of the 1,000 requests return 429 and test nothing.
- Use many test users, because the limit and the duplicate guard are per user.
- Release all requests together with a barrier. k6 or a small .NET program works.
- Repeat each test at least 20 times, since races are not deterministic.
- Run once against one API process and once against two that share the database.

### 17.2 The main check

After every test, this must return no rows. It treats every spelling of all-day as the same value, so it can also find G1:

```sql
WITH r AS (
    SELECT br.BookingId, br.SpaceId, br.StartDate, br.EndDate,
           CASE WHEN ISNULL(b.ShiftType,'') IN ('','24_7','24/7','24-by-7','1') THEN 'all'
                WHEN LOWER(b.ShiftType) LIKE '%morning%' OR b.ShiftType='2' THEN 'morning'
                WHEN LOWER(b.ShiftType) LIKE '%evening%' OR LOWER(b.ShiftType)='night'
                     OR b.ShiftType='3' THEN 'evening'
                ELSE 'all' END AS Shift
    FROM dbo.WN_BookingRooms(NULL) br
    JOIN dbo.WN_Bookings b ON b.Id = br.BookingId
    WHERE b.IsDeleted = 0 AND b.BookingStatusId IN (1,2,5,33)
)
SELECT x.SpaceId, x.BookingId, y.BookingId
FROM r x JOIN r y
  ON x.SpaceId = y.SpaceId AND x.BookingId < y.BookingId
 AND x.StartDate < y.EndDate AND x.EndDate > y.StartDate
 AND (x.Shift = 'all' OR y.Shift = 'all' OR x.Shift = y.Shift);
```

Day passes that share one space by seat need a separate capacity check, because their overlap can be legitimate.

**Metrics for every test:** successes, refusals, errors by type, p50, p95 and p99 latency, throughput, lock wait time, deadlock count (Extended Events), timeouts, and open connections.

### 17.3 Required scenarios

| # | Test | Preconditions | Method | Expected behaviour | Success criteria | Database validation |
|---|---|---|---|---|---|---|
| 1 | 2 simultaneous | 1 free office, 2 users | Barrier release, same dates | 1 booked, 1 refused | Exactly 1 success | Main check; 1 active row |
| 2 | 10 simultaneous | Same, 10 users | Same | 1 booked, 9 refused | Exactly 1 success | Same |
| 3 | 100 simultaneous | Same, 100 users | Same | 1 booked; others refused, some may time out | Exactly 1 success | Same; no orphan challans |
| 4 | 1,000 simultaneous | Same, 1,000 users | Several load generators | 1 booked; queues, timeouts and pool exhaustion likely | Exactly 1 success; API recovers afterwards | Same; no open transactions left |
| 5 | Same space | 1 office, mixed endpoints | Customer, smart and admin calls together | 1 booked | Exactly 1 success | Main check |
| 6 | Different spaces | 50 free offices, 50 users | One office each | All succeed; may run one by one, with possible deadlocks (G5) | 50 successes and 0 deadlocks. Failure here confirms G5 | 50 rows; deadlock report |
| 7 | Overlapping durations | 1 office | 1, 3 and 6 month ranges plus adjacent ranges | No overlapping pair saved; adjacent ranges both saved | Main check empty | Compare saved ranges |
| 8 | Duplicate API requests | 5 free seats, 1 user | Same smart request 5 times: in sequence, then together | In sequence: the same booking returned. Together: possibly more than one seat | Target is 1 booking; more confirms the unlocked guard | Rows per user and period |
| 9 | Booking against cancellation | 1 office, 1 Pending booking | Cancel and book together | Refused if booking runs first; accepted if cancel runs first | At most 1 active booking | Main check; cancelled booking's challan is void |

### 17.4 Tests for the gaps found

| # | Test | Expected today | Expected after the fix |
|---|---|---|---|
| 10 | Admin books `24/7`, then a morning booking of the same office | Both saved (G1) | Second refused |
| 11 | Branch transfer accept against a new booking, repeated | Occasional double booking (G2) | Never |
| 12 | No Show, rebook, reactivate the first booking | Both active (G3) | Reactivation refused |
| 13 | Stop the API during a branch transfer | Partial data (G2) | Nothing saved |
| 14 | Same payment callback sent 10 times together | One payment applied | Same |
| 15 | Two free-room bookings using the last free hour | One accepted | Same |

For test 11, a debugger breakpoint or a temporary `WAITFOR DELAY` in the isolated copy makes the narrow window easy to hit.

---

## 18. Technical Conclusion

WorkNest uses **pessimistic, database-level concurrency control**. Its central procedure is correct in structure: it locks a key range that includes the empty gap, re-checks under the lock, and writes in the same transaction. The approach suits this system, because conflicts are costly, the number of spaces is small, and one database already serves every client.

The verdict is **partially protected**, for two reasons:

- **A correct lock around an incorrect condition gives no protection.** G1 shows this: the lock behaves properly while the comparison misses the conflict.
- **A lock hint without a transaction is not a lock strategy.** G2 shows this: the code looks protected but releases the lock at the end of the statement.

Fixing R1 to R4 would bring every reviewed path to the standard of the main one. The same review should then be repeated on the live database, followed by the tests in section 17.

---

## 19. Source Code References

### API

| Topic | Reference |
|---|---|
| Create, smart and admin booking endpoints | `WorkNest.API/Controllers/BookingController.cs:275-328` |
| Status, cancel, reassign endpoints | `BookingController.cs:371-483` |
| Booking services | `WorkNest.Application/Services/BookingService.cs:406-462`, `:467-666`, `:779-827`, `:873-884` |
| Shift value chosen for admin bookings | `BookingService.cs:616` |
| Booking transaction | `WorkNest.Infrastructure/Repositories/DbRepository.cs:1338-1524` |
| Raw shift written back | `DbRepository.cs:1460` |
| Smart insert | `DbRepository.cs:1526-1574` |
| In-process conversion lock | `WorkNest.Application/Services/AgreementService.cs:717-776` |
| Branch transfer, no transaction | `WorkNest.Infrastructure/Repositories/TransferRepository.cs:756-800` |
| Day pass transaction | `WorkNest.Infrastructure/Repositories/DayPassRepository.cs:183-219` |
| End booking and undo | `BookingEndRepository.cs:150-294`, `BookingRoomEndRepository.cs:263-422` |
| Shared space-hold check | `WorkNest.Infrastructure/Repositories/SpaceHoldCheck.cs` |
| Invoice locks | `InvoiceController.cs:1009-1016`, `:1905-1945`; `RecurringInvoicer.cs:78-99` |
| Error mapping | `WorkNest.API/Middleware/ExceptionMiddleware.cs` |

### Database scripts (under `Database/`)

| Procedure | Script | Deployed body matches |
|---|---|---|
| `WN_Bookings_Insert` | `MultiRoom/MRQ_06_bookings_insert.txt:14` | Yes |
| `WN_Bookings_InsertSmart` | `MultiRoom/MRQ_07_bookings_insert_smart.txt:11` | Yes |
| `WN_Bookings_Update` | `MultiRoom/MRQ_12_bookings_update.txt:14` | Yes |
| `WN_Bookings_Reassign` | `MultiRoom/MRQ_13_bookings_reassign.txt:14` | Yes |
| `WN_Bookings_Extend` | `MultiRoom/MRQ_80_bookings_extend.txt:13` | Yes |
| `WN_Quotations_ConvertToBooking` | `MultiRoom/MRQ_81_convert_finds_booking.txt:15` | Yes |
| `WN_Booking_TransferSpace` | `Transfers/TRF_04_transfer_split_first_month.sql:27` | Yes |
| `WN_BookingRoom_Transfer` | `CombinedInvoice/CMB_61_transfer_messages.txt:1137` | Yes |
| `WN_TransferRequest_AcceptWithSpace` | `CombinedInvoice/CMB_61_transfer_messages.txt:1703` | Yes |
| `WN_TransferRequest_FinalizeInternal` | `CombinedInvoice/CMB_61_transfer_messages.txt:1933` | Yes |
| `WN_TransferRequest_ResolveMatch` | `Transfers/TR_02_branch_transfer.sql:1046` | Yes |
| `WN_Bookings_InsertFreeMeetingRoom` | `Fix_Procedures_UseSystemTime.sql:1961` | Yes |
| `WN_DayPass_LockBookingRange` | `Optimization/SQLMOVE_12_day_pass.sql:130` | Yes |
| `WN_SpaceHold_ForBookingEnd` | `Optimization/SQLMOVE_28_space_hold_transfer_credit_history.sql:28` | Yes |
| `WN_RecordInvoicePayment` | `CombinedInvoice/CMB_73_record_payment_checks.txt:27` | Yes |
| `WN_Bookings_SetCreateBreakdown` | `Optimization/SQLMOVE_19_dbrepository_fallbacks.sql:144` | Deployed text read; not compared |
| `WN_Bookings_UpdateStatus`, `WN_Bookings_Cancel`, `WN_OneBill_RecordPayment` | No exact match found; deployed text used | No |

The history of the locking work is described in `Database/Booking/BK_02_booking_concurrency.txt`. It records that reassign and date changes once lacked this protection and were brought in line with `WN_Bookings_Insert`.

---

# Appendix: Three Explanations

## A. For a non-technical person

Imagine a hotel desk with one key left and two guests asking at the same moment. If two receptionists both look at the board, both see a key and both say yes, one guest will be disappointed.

WorkNest avoids this by letting only one receptionist handle a given room at a time. The second waits a moment, looks at the board again, sees that the key is gone, and says so honestly.

This works well for the normal way of booking. The review found a few side doors where the rule is not followed properly, for example when a customer moves to another branch. It also found that two labels meaning "all day" are not always recognised as the same thing. These can be fixed.

## B. For a software engineering interview

> The booking flow has a classic check-then-act race. We handle it with pessimistic locking in SQL Server. The stored procedure opens a transaction and runs a select on the bookings for that space with `UPDLOCK` and `HOLDLOCK`. `HOLDLOCK` gives key-range locks, so it protects the gap even when the space has no bookings yet. `UPDLOCK` makes two such reads conflict, so the second request waits instead of both reading "free". Then we run the overlap check, insert, and commit. The second request wakes up, re-checks, and is refused.
>
> The lock is in the database, so it works with several API instances. An in-memory lock would not. We can't use a unique index, because it only catches equal values, not overlapping ranges.
>
> It isn't perfect. In a review we found one path that used the same hints without a transaction, so the locks were released too early. We also found stored values that didn't match the comparison, so the check missed a conflict even though the lock was correct. And a missing index on another column made the lock much wider than intended. I'd fix those first, then add deadlock retries and idempotency keys.

**Likely follow-up questions**

- *Why not SERIALIZABLE everywhere?* More blocking and deadlocks for no benefit on unrelated reads.
- *Why not optimistic concurrency?* A version column detects changes to an existing row. Here the conflict is a new row that did not exist.
- *What about read committed snapshot?* The hinted read still takes locks, and the check that follows is a new statement, so it sees the committed booking.
- *How would you prove it?* Release many requests through a barrier, then query for overlapping active bookings. We have a plan, but it has not been run yet.

## C. Spoken explanation for a professor (about 80 seconds)

> I work on a product called WorkNest. It manages coworking spaces, so people book offices, desks and meeting rooms from a website or a mobile app.
>
> One problem looked simple at first. What happens when two people book the last office at the same moment? Each request checks if the office is free, and both can get the answer "yes" before either one saves. Each request is correct alone, but together they give a wrong result.
>
> In our system, the database solves this. The first request locks the booking range for that office. The second has to wait. When it continues, it checks again, sees the new booking, and is refused. This also works with more than one server, because they all share one database.
>
> What I learned is that a lock alone is not enough. When we reviewed the system, we found one place where the lock was released too early, and another where the lock was fine but the condition was wrong. So correctness depends on the whole path, not one line of code.
>
> Our system still depends on a single database. That made me curious about what happens when there isn't one place to put the lock, and how separate machines can agree. That is why I'm interested in distributed systems research.

**Before using explanations B and C:** the words "we" and "our system" are deliberate. This report verifies what the system does, not who wrote each part. Say "I" only for work you personally did, and be ready to say that the load tests are planned but not yet run. Check that the motivation in the last paragraph is true for you, and change it if it is not.
