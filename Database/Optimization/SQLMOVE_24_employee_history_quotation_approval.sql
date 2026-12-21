-- =====================================================================================================================
-- SQLMOVE_24: batch 24 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4).
-- BookingEmployeeRepository.cs (employee history of a booking, CMS) and QuotationApprovalRepository.cs (quotation discount approval,
-- QAPR_01). 10 new procedures, each doing what the C# does today:
--   dbo.WN_BookingEmployees_GetHistory          <- BookingEmployeeRepository.GetHistoryAsync (8 result sets, one per source, in the C#'s order)
--   dbo.WN_Quotations_GetApprovalInfo           <- QuotationApprovalRepository.GetInfoAsync
--   dbo.WN_Quotations_ListApprovals             <- QuotationApprovalRepository.ListAsync (@M, @PendingOnly, @Locs: NULL = filter not used)
--   dbo.WN_Quotations_GetDueApprovalReminders   <- QuotationApprovalRepository.GetDueRemindersAsync
--   dbo.WN_Quotations_SetDiscountReason         <- QuotationApprovalRepository.SetDiscountReasonAsync
--   dbo.WN_Quotations_MarkApprovalNotSubmitted  <- QuotationApprovalRepository.MarkNotSubmittedAsync (returns the rows changed)
--   dbo.WN_Quotations_SubmitForApproval         <- QuotationApprovalRepository.SubmitAsync (returns the rows changed)
--   dbo.WN_Quotations_DecideApproval            <- QuotationApprovalRepository.DecideAsync (returns the rows changed)
--   dbo.WN_Quotations_MarkApprovalReminded      <- QuotationApprovalRepository.MarkRemindedAsync
--   dbo.WN_Quotations_CopyDiscountReason        <- QuotationApprovalRepository.CopyReasonToNewVersionAsync
-- QuotationApprovalRepository.IsSetUpAsync (the QAPR_01 check that turns the feature on) stays in the C#.
-- The three procedures that "return the rows changed" keep NOCOUNT OFF: the C# reads ExecuteNonQuery's count.
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script (QAPR_01 included), before the API version that calls these.
-- Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- Employee history (CMS): read-only sources. "The people of a booking": on one of its rooms now or before (WN_BookingAttendants)
-- or added as a request (WN_BookingEmployeeRequests). One result set per source, in this order.
CREATE OR ALTER PROCEDURE dbo.WN_BookingEmployees_GetHistory
    @B INT
AS
BEGIN
    SET NOCOUNT ON;

    -- 1. the people
    SELECT p.PersonId, p.Name, p.IdNumber FROM dbo.WN_Persons p WITH (NOLOCK)
     WHERE p.PersonId IN (
        SELECT ba.PersonId FROM dbo.WN_BookingAttendants ba WITH (NOLOCK) WHERE ba.BookingDetailId IN
            (SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
               JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = @B)
        UNION
        SELECT r.PersonId FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK) WHERE r.BookingId = @B);

    -- 2. their machine ids
    SELECT m.PersonId, m.MachineID FROM dbo.WN_HIK_PersonMap m WITH (NOLOCK) WHERE m.PersonId IN (
        SELECT ba.PersonId FROM dbo.WN_BookingAttendants ba WITH (NOLOCK) WHERE ba.BookingDetailId IN
            (SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
               JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = @B)
        UNION
        SELECT r.PersonId FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK) WHERE r.BookingId = @B);

    -- 3. the requests
    SELECT r.PersonId, r.AddedAt, r.RemovedAt, u.Email AS AddedByEmail
      FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK)
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = r.AddedByUserId
     WHERE r.BookingId = @B;

    -- Audit rows (WN_AuditLog.ChangedAt is UTC). The JSON of these small tables is read by the C#.
    -- 4. room assignments
    SELECT a.ChangedAt, a.Operation, a.OldValues, a.NewValues, a.ChangedByUserEmail
      FROM dbo.WN_AuditLog a WITH (NOLOCK)
     WHERE a.EntityName = N'WN_BookingAttendants'
       AND ISJSON(COALESCE(a.NewValues, a.OldValues)) = 1
       AND TRY_CAST(JSON_VALUE(COALESCE(a.NewValues, a.OldValues), '$.BookingDetailId') AS INT) IN
            (SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
               JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = @B);

    -- 5. door access
    SELECT a.ChangedAt, a.Operation, a.OldValues, a.NewValues, a.ChangedByUserEmail
      FROM dbo.WN_AuditLog a WITH (NOLOCK)
     WHERE a.EntityName = N'WN_AccessStatus'
       AND ISJSON(COALESCE(a.NewValues, a.OldValues)) = 1
       AND TRY_CAST(JSON_VALUE(COALESCE(a.NewValues, a.OldValues), '$.BookingDetailId') AS INT) IN
            (SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
               JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = @B);

    -- 6. e-mail changes of the people
    SELECT a.ChangedAt, a.RecordId, a.OldValues, a.NewValues, a.ChangedByUserEmail
      FROM dbo.WN_AuditLog a WITH (NOLOCK)
     WHERE a.EntityName = N'WN_Persons' AND a.Operation = 'U'
       AND a.RecordId IN (SELECT CAST(x.PersonId AS NVARCHAR(64)) FROM (
            SELECT ba.PersonId FROM dbo.WN_BookingAttendants ba WITH (NOLOCK) WHERE ba.BookingDetailId IN
                (SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                   JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = @B)
            UNION
            SELECT r.PersonId FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK) WHERE r.BookingId = @B) x);

    -- 7. Fingerprints / faces: the vault tables' audit rows (written when the template is vaulted after a capture).
    SELECT a.ChangedAt, a.EntityName, JSON_VALUE(a.NewValues, '$.employee_no') AS EmployeeNo,
           JSON_VALUE(a.NewValues, '$.finger_no') AS FingerNo, a.ChangedByUserEmail
      FROM dbo.WN_AuditLog a WITH (NOLOCK)
     WHERE a.EntityName IN (N'WN_HIK_FpVault', N'WN_HIK_FaceVault') AND a.Operation IN ('I', 'U')
       AND JSON_VALUE(a.NewValues, '$.employee_no') IN
           (SELECT m.MachineID FROM dbo.WN_HIK_PersonMap m WITH (NOLOCK) WHERE m.PersonId IN (
                SELECT ba.PersonId FROM dbo.WN_BookingAttendants ba WITH (NOLOCK) WHERE ba.BookingDetailId IN
                    (SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                       JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = @B)
                UNION
                SELECT r.PersonId FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK) WHERE r.BookingId = @B));

    -- 8. cards
    SELECT k.Created_at, k.Employee_no, k.Card_no, u.Email AS ByEmail
      FROM dbo.WN_HIK_Cards k WITH (NOLOCK)
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = k.Created_by
     WHERE k.Created_at IS NOT NULL AND k.Employee_no IN
           (SELECT m.MachineID FROM dbo.WN_HIK_PersonMap m WITH (NOLOCK) WHERE m.PersonId IN (
                SELECT ba.PersonId FROM dbo.WN_BookingAttendants ba WITH (NOLOCK) WHERE ba.BookingDetailId IN
                    (SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                       JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = @B)
                UNION
                SELECT r.PersonId FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK) WHERE r.BookingId = @B));
END;
GO

-- The approval state of one quotation (QuotationApprovalRepository.InfoSelect).
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_GetApprovalInfo
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT q.Id, q.DiscountReason, q.ApprovalStatus, q.ApprovalManagerUserId, mu.Name AS ManagerName,
            q.ApprovalSubmittedAt, q.ApprovalDecidedAt, q.ApprovalDecidedByUserId, q.ApprovalNote, q.LastReminderAt, q.CreatedById,
            cu.Name AS ExecutiveName, s.LocationId,
            (SELECT TOP 1 h.ByUserId FROM dbo.WN_QuotationHistory h WITH (NOLOCK)
               WHERE h.QuotationId = q.Id AND h.Action IN ('submitted', 'resubmitted') ORDER BY h.Id DESC) AS SubmittedByUserId
        FROM dbo.WN_Quotations q WITH (NOLOCK)
        LEFT JOIN dbo.WN_Users mu WITH (NOLOCK) ON mu.Id = q.ApprovalManagerUserId
        LEFT JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = q.CreatedById
        LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
     WHERE q.Id = @Id;
END;
GO

-- The approvals list. @M: the manager (NULL = every manager). @PendingOnly: only 'PendingManager'.
-- @Locs: comma list of location ids from the caller's claims (NULL = every location; '-1' = none).
-- Not sent to a manager yet ('NotSubmitted'): not in the lists.
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_ListApprovals
    @M           INT = NULL,
    @PendingOnly BIT = 0,
    @Locs        VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT q.Id, q.DiscountReason, q.ApprovalStatus, q.ApprovalManagerUserId, mu.Name AS ManagerName,
            q.ApprovalSubmittedAt, q.ApprovalDecidedAt, q.ApprovalDecidedByUserId, q.ApprovalNote, q.LastReminderAt, q.CreatedById,
            cu.Name AS ExecutiveName, s.LocationId,
            (SELECT TOP 1 h.ByUserId FROM dbo.WN_QuotationHistory h WITH (NOLOCK)
               WHERE h.QuotationId = q.Id AND h.Action IN ('submitted', 'resubmitted') ORDER BY h.Id DESC) AS SubmittedByUserId
        FROM dbo.WN_Quotations q WITH (NOLOCK)
        LEFT JOIN dbo.WN_Users mu WITH (NOLOCK) ON mu.Id = q.ApprovalManagerUserId
        LEFT JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = q.CreatedById
        LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
     WHERE q.ApprovalStatus IS NOT NULL AND q.ApprovalStatus <> 'NotSubmitted'
       AND (@PendingOnly = 0 OR q.ApprovalStatus = 'PendingManager')
       AND (@M IS NULL OR q.ApprovalManagerUserId = @M)
       AND (@Locs IS NULL OR s.LocationId IN (SELECT Id FROM @L))
     ORDER BY ISNULL(q.ApprovalSubmittedAt, q.CreatedDate) DESC
    OPTION (RECOMPILE);
END;
GO

-- Quotations waiting for the manager whose last reminder (or the submission) is at or before @Cut.
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_GetDueApprovalReminders
    @Cut DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    SELECT q.Id, q.DiscountReason, q.ApprovalStatus, q.ApprovalManagerUserId, mu.Name AS ManagerName,
            q.ApprovalSubmittedAt, q.ApprovalDecidedAt, q.ApprovalDecidedByUserId, q.ApprovalNote, q.LastReminderAt, q.CreatedById,
            cu.Name AS ExecutiveName, s.LocationId,
            (SELECT TOP 1 h.ByUserId FROM dbo.WN_QuotationHistory h WITH (NOLOCK)
               WHERE h.QuotationId = q.Id AND h.Action IN ('submitted', 'resubmitted') ORDER BY h.Id DESC) AS SubmittedByUserId
        FROM dbo.WN_Quotations q WITH (NOLOCK)
        LEFT JOIN dbo.WN_Users mu WITH (NOLOCK) ON mu.Id = q.ApprovalManagerUserId
        LEFT JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = q.CreatedById
        LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
     WHERE q.ApprovalStatus = 'PendingManager' AND ISNULL(q.LastReminderAt, q.ApprovalSubmittedAt) <= @Cut
     ORDER BY q.ApprovalSubmittedAt;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Quotations_SetDiscountReason
    @R  NVARCHAR(1000),
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations SET DiscountReason = @R WHERE Id = @Id;
END;
GO

-- NOCOUNT stays OFF: the C# reads the rows changed (1 = it was not marked yet).
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_MarkApprovalNotSubmitted
    @Id INT
AS
BEGIN
    UPDATE dbo.WN_Quotations SET ApprovalStatus = 'NotSubmitted' WHERE Id = @Id AND ApprovalStatus IS NULL;
END;
GO

-- NOCOUNT stays OFF: the C# reads the rows changed (0 = already waiting for a manager).
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_SubmitForApproval
    @M   INT,
    @Now DATETIME2,
    @Id  INT
AS
BEGIN
    UPDATE dbo.WN_Quotations SET ApprovalStatus = 'PendingManager', ApprovalManagerUserId = @M,
            ApprovalSubmittedAt = @Now, ApprovalDecidedAt = NULL, ApprovalDecidedByUserId = NULL, ApprovalNote = NULL, LastReminderAt = NULL
        WHERE Id = @Id AND ISNULL(ApprovalStatus, '') <> 'PendingManager';
END;
GO

-- NOCOUNT stays OFF: the C# reads the rows changed (0 = not waiting for a manager). @S: 'Approved' or 'SentBack'.
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_DecideApproval
    @S    VARCHAR(20),
    @Now  DATETIME2,
    @By   INT,
    @Note NVARCHAR(1000),
    @Id   INT
AS
BEGIN
    UPDATE dbo.WN_Quotations SET ApprovalStatus = @S, ApprovalDecidedAt = @Now,
            ApprovalDecidedByUserId = @By, ApprovalNote = @Note
        WHERE Id = @Id AND ApprovalStatus = 'PendingManager';
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Quotations_MarkApprovalReminded
    @Now DATETIME2,
    @Id  INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations SET LastReminderAt = @Now WHERE Id = @Id;
END;
GO

-- A new version of a quotation keeps the discount reason of the version it came from.
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_CopyDiscountReason
    @Src INT,
    @New INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE n SET n.DiscountReason = q.DiscountReason
        FROM dbo.WN_Quotations n JOIN dbo.WN_Quotations q ON q.Id = @Src WHERE n.Id = @New;
END;
GO
