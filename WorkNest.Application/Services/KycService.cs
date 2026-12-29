using WorkNest.Application.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using WorkNest.Application.DTOs.Announcement;
using WorkNest.Application.DTOs.Kyc;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Configurations;
using WorkNest.Common.Constants;
using WorkNest.Domain.Entities;

namespace WorkNest.Application.Services
{
    public class KycService : IKycService
    {
        private readonly IDbRepository _db;
        private readonly IKycFileStorage _fileStorage;
        private readonly KycStorageSettings _settings;
        private readonly IRecordScopeRepository _scope;
        private readonly IAnnouncementService? _announcements;
        private readonly IEmailService? _email;
        private readonly IConfiguration? _config;

        public KycService(
            IDbRepository db,
            IKycFileStorage fileStorage,
            IOptions<KycStorageSettings> settings,
            IRecordScopeRepository scope,
            IAnnouncementService? announcements = null,
            IEmailService? email = null,
            IConfiguration? config = null)
        {
            _db = db;
            _fileStorage = fileStorage;
            _settings = settings.Value;
            _scope = scope;
            _announcements = announcements;
            _email = email;
            _config = config;
        }

        public async Task<(IEnumerable<KycCustomerListItemViewModel> Items, int Total)> GetCustomerKycListAsync(
            int page,
            int limit,
            string? search,
            IReadOnlyCollection<int>? locationIds,
            string? status = null,
            string? callerRole = null,
            int? callerUserId = null,
            bool awaitingMe = false)
        {
            // A location-bound caller with no location assigned sees nobody (it used to mean "every location").
            if (locationIds is { Count: 0 }) return (Enumerable.Empty<KycCustomerListItemViewModel>(), 0);

            IEnumerable<KycCustomerListItemViewModel> rows;
            int total;
            string? statusFilter = KycApprovalRules.NormaliseStatus(status);
            bool forManager = Roles.IsSalesManager(callerRole) && callerUserId is > 0;
            if (awaitingMe && !forManager) return (Enumerable.Empty<KycCustomerListItemViewModel>(), 0);
            if (awaitingMe)
            {
                // Only the customers with documents waiting for this sales manager: read them all, keep those, page here.
                var waiting = await AwaitingMeRowsAsync(search, locationIds, callerRole, callerUserId);
                int size = limit < 1 ? 20 : limit;
                total = waiting.Count;
                rows = waiting.Where(c => statusFilter == null || string.Equals(c.OverallStatus, statusFilter, StringComparison.OrdinalIgnoreCase))
                              .Skip((Math.Max(page, 1) - 1) * size).Take(size).ToList();
                if (statusFilter != null) total = waiting.Count(c => string.Equals(c.OverallStatus, statusFilter, StringComparison.OrdinalIgnoreCase));
            }
            else if (statusFilter != null)
            {
                // The KYC Status is worked out from each row's document counts, after the procedure: read every customer of the
                // caller's locations, keep the ones with that status and page here, newest first like the procedure.
                var all = new Dictionary<int, KycCustomerListItemViewModel>();
                foreach (var locationId in locationIds == null ? new int?[] { null } : locationIds.Distinct().Select(l => (int?)l))
                    foreach (var row in (await _db.GetCustomersKycListDbAsync(1, int.MaxValue, search, locationId)).Rows)
                        all.TryAdd(row.Id, row);
                var matching = all.Values.Where(c => string.Equals(c.OverallStatus, statusFilter, StringComparison.OrdinalIgnoreCase))
                                         .OrderByDescending(c => c.Id).ToList();
                int pageSize = limit < 1 ? 20 : limit;
                total = matching.Count;
                rows = matching.Skip((Math.Max(page, 1) - 1) * pageSize).Take(pageSize).ToList();
            }
            else if (locationIds == null || locationIds.Count == 1)
            {
                (rows, total) = await _db.GetCustomersKycListDbAsync(page, limit, search, locationIds?.First());
            }
            else
            {
                // The list procedure takes one location: read each location's customers in full, merge them (a customer
                // can be in several) and page here, newest first like the procedure.
                var merged = new Dictionary<int, KycCustomerListItemViewModel>();
                foreach (var locationId in locationIds.Distinct())
                    foreach (var row in (await _db.GetCustomersKycListDbAsync(1, int.MaxValue, search, locationId)).Rows)
                        merged.TryAdd(row.Id, row);
                int size = limit < 1 ? 20 : limit;
                total = merged.Count;
                rows = merged.Values.OrderByDescending(c => c.Id).Skip((Math.Max(page, 1) - 1) * size).Take(size).ToList();
            }

            // Calculate completeness percentage and status dynamically for each customer
            var activeTypes = (await _db.GetActiveKycDocumentTypesDbAsync(null)).ToList();

            var resultList = new List<KycCustomerListItemViewModel>();
            foreach (var customer in rows)
            {
                var docs = (await _db.GetCustomerKycDocumentsDbAsync(customer.Id, includeInactive: false)).ToList();
                var (percent, completeness) = EvaluateCustomerCompleteness(customer.Category, activeTypes, docs);
                customer.CompletenessPercentage = percent;
                customer.CompletenessStatus = completeness;
                if (forManager) customer.PendingForYouCount = (await PendingForCallerAsync(docs, callerRole, callerUserId)).Count;
                resultList.Add(customer);
            }

            return (resultList, total);
        }

        public async Task<int> CountAwaitingMeAsync(IReadOnlyCollection<int>? locationIds, string? callerRole, int? callerUserId)
        {
            if (!Roles.IsSalesManager(callerRole) || callerUserId is not > 0 || locationIds is { Count: 0 }) return 0;
            return (await AwaitingMeRowsAsync(null, locationIds, callerRole, callerUserId)).Count;
        }

        public async Task<(bool Success, string Message, int Verified)> VerifyCustomerPendingAsync(int customerId, int userId, string userRole, IReadOnlyCollection<int>? locationIds)
        {
            if (!Roles.IsAdminRole(userRole) && !Roles.IsSalesManager(userRole)) return (false, KycApprovalRules.NotYourExecutive, 0);
            if (!await ReachesCustomerAsync(customerId, locationIds))
                return (false, "Access denied: the customer is outside your assigned location.", 0);
            var docs = (await _db.GetCustomerKycDocumentsDbAsync(customerId, includeInactive: false)).ToList();
            var ids = await PendingForCallerAsync(docs, userRole, userId);
            if (ids.Count == 0) return (false, "No documents are waiting for your verification.", 0);
            int verified = 0;
            foreach (var id in ids)
            {
                var (ok, _) = await VerifyOrRejectDocumentAsync(id, KycDocumentStatus.Verified, null, userId, userRole, locationIds);
                if (ok) verified++;
            }
            return verified == 0
                ? (false, "No document could be verified.", 0)
                : (true, verified == 1 ? "1 document verified." : $"{verified} documents verified.", verified);
        }

        /// <summary>The pending documents (of these) that the caller may verify.</summary>
        private async Task<List<int>> PendingForCallerAsync(List<CustomerKYCDocument> docs, string? callerRole, int? callerUserId) =>
            await VerifiableDocumentIdsAsync(docs.Where(d => d.IsActive && d.Status == KycDocumentStatus.Pending).ToList(), callerRole, callerUserId);

        /// <summary>Every customer of the caller's locations with at least one document waiting for this sales manager, newest first.</summary>
        private async Task<List<KycCustomerListItemViewModel>> AwaitingMeRowsAsync(string? search, IReadOnlyCollection<int>? locationIds, string? callerRole, int? callerUserId)
        {
            var all = new Dictionary<int, KycCustomerListItemViewModel>();
            foreach (var locationId in locationIds == null ? new int?[] { null } : locationIds.Distinct().Select(l => (int?)l))
                foreach (var row in (await _db.GetCustomersKycListDbAsync(1, int.MaxValue, search, locationId)).Rows)
                    all.TryAdd(row.Id, row);
            var waiting = new List<KycCustomerListItemViewModel>();
            foreach (var c in all.Values.Where(c => c.PendingDocsCount > 0).OrderByDescending(c => c.Id))
            {
                var docs = (await _db.GetCustomerKycDocumentsDbAsync(c.Id, includeInactive: false)).ToList();
                if ((await PendingForCallerAsync(docs, callerRole, callerUserId)).Count > 0) waiting.Add(c);
            }
            return waiting;
        }

        public async Task<CustomerKycPageViewModel?> GetCustomerKycPortalAsync(
            string customerIdOrGuid,
            IReadOnlyCollection<int>? locationIds,
            string? callerRole,
            int? callerUserId)
        {
            var customer = await _db.GetCustomerByIdOrGuidDbAsync(customerIdOrGuid);
            if (customer == null) return null;

            int customerId = Convert.ToInt32(customer["Id"]);

            // Location Scoping Check (answers like a missing customer)
            if (!await ReachesCustomerAsync(customerId, locationIds)) return null;

            string? company = customer.TryGetValue("Company", out var comp) && comp != null ? comp.ToString() : null;
            var (category, isUnrecognized, warningMessage) = KycCategoryMapper.ResolveCategory(company);

            var activeDocTypes = (await _db.GetActiveKycDocumentTypesDbAsync(category)).ToList();
            var uploadedDocs = (await _db.GetCustomerKycDocumentsDbAsync(customerId, includeInactive: false)).ToList();

            // Folder Name
            string folderName = uploadedDocs.FirstOrDefault()?.FolderName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(folderName))
            {
                string custCode = customer["Code"]?.ToString() ?? $"WN{customerId:D5}";
                string shortGuid = Guid.NewGuid().ToString("N")[..12].ToLowerInvariant();
                folderName = $"{custCode}_{shortGuid}";
            }

            // Build Dropdown Options
            var dropdownOptions = BuildDropdownOptions(activeDocTypes, uploadedDocs, category);

            // Build Person Slots (for AllowMultiple / PERSON_IDENTITY)
            var personSlots = BuildPersonSlots(uploadedDocs);

            // Build Checklist Groups
            var checklistGroups = BuildChecklist(activeDocTypes, uploadedDocs, category);

            // Evaluate Overall Completeness
            var (completenessPercent, _) = EvaluateCustomerCompleteness(category, activeDocTypes, uploadedDocs);

            // The documents this caller may verify or reject: all for an admin, their own executives' uploads for a sales manager.
            var verifiableIds = await VerifiableDocumentIdsAsync(uploadedDocs, callerRole, callerUserId);
            bool canVerifyAndReject = Roles.IsAdminRole(callerRole ?? "") || verifiableIds.Count > 0;

            // Overall Status
            string overallStatus = "Pending Upload";
            string overallBadgeClass = "badge-secondary";
            if (uploadedDocs.Count > 0)
            {
                if (uploadedDocs.Any(d => d.Status == KycDocumentStatus.Rejected))
                {
                    overallStatus = "Action Required (Rejected Documents)";
                    overallBadgeClass = "badge-danger";
                }
                else if (uploadedDocs.Any(d => d.Status == KycDocumentStatus.Pending))
                {
                    overallStatus = "Under Review (Pending Verification)";
                    overallBadgeClass = "badge-warning";
                }
                else if (uploadedDocs.All(d => d.Status == KycDocumentStatus.Verified) && completenessPercent == 100)
                {
                    overallStatus = "Fully Verified";
                    overallBadgeClass = "badge-success";
                }
                else if (uploadedDocs.All(d => d.Status == KycDocumentStatus.Verified))
                {
                    overallStatus = "Partially Verified";
                    overallBadgeClass = "badge-info";
                }
            }

            return new CustomerKycPageViewModel
            {
                CustomerId = customerId,
                CustomerGuid = customer.TryGetValue("IdGUID", out var g) && g is Guid guidVal ? guidVal : Guid.Empty,
                CustomerCode = customer["Code"]?.ToString() ?? $"WN{customerId:D5}",
                FullName = customer["FullName"]?.ToString() ?? "",
                Company = company,
                Email = customer["Email"]?.ToString() ?? "",
                PhoneNumber = customer.TryGetValue("PhoneNumber", out var ph) && ph != null ? ph.ToString() : null,
                CnicOrPassport = customer.TryGetValue("CnicOrPassport", out var cnic) && cnic != null ? cnic.ToString() : null,
                Address = customer.TryGetValue("Address", out var addr) && addr != null ? addr.ToString() : null,
                CityName = customer.TryGetValue("CityName", out var city) && city != null ? city.ToString() : null,
                Category = category,
                IsCategoryUnrecognized = isUnrecognized,
                WarningMessage = warningMessage,
                FolderName = folderName,
                CanVerifyAndReject = canVerifyAndReject,
                VerifiableDocumentIds = verifiableIds,
                CompletenessPercentage = completenessPercent,
                OverallStatus = overallStatus,
                OverallBadgeClass = overallBadgeClass,
                AvailableDocumentTypes = dropdownOptions,
                ExistingPersonSlots = personSlots,
                ChecklistGroups = checklistGroups,
                UploadedDocuments = uploadedDocs
            };
        }

        public async Task<(bool Success, string Message, int? DocumentId)> UploadOrReplaceDocumentAsync(
            int customerId,
            int documentTypeId,
            byte slotNo,
            string? holderName,
            DateTime? expiryDate,
            IFormFile file,
            int uploadedByUserId,
            IReadOnlyCollection<int>? locationIds)
        {
            if (file == null || file.Length == 0)
            {
                return (false, "Please select a valid file to upload.", null);
            }

            // Location Scoping Check
            if (!await ReachesCustomerAsync(customerId, locationIds))
            {
                return (false, "Access denied: Customer does not belong to your assigned location.", null);
            }

            var customer = await _db.GetCustomerByIdOrGuidDbAsync(customerId.ToString());
            if (customer == null)
            {
                return (false, "Customer not found.", null);
            }

            string? company = customer.TryGetValue("Company", out var comp) && comp != null ? comp.ToString() : null;
            var (category, _, _) = KycCategoryMapper.ResolveCategory(company);

            // Validate Document Type Server-Side
            var activeTypes = await _db.GetActiveKycDocumentTypesDbAsync(category);
            var docType = activeTypes.FirstOrDefault(t => t.Id == documentTypeId);
            if (docType == null)
            {
                return (false, "Selected document type is not applicable for this customer category or is inactive.", null);
            }

            // Validate Holder Name if required
            if ((docType.RequiresHolderName || docType.AllowMultiple) && string.IsNullOrWhiteSpace(holderName))
            {
                return (false, $"Holder Name is required for {docType.Name}.", null);
            }

            // Validate Expiry Date if required
            if (docType.RequiresExpiry && !expiryDate.HasValue)
            {
                return (false, $"Expiry Date is required for {docType.Name}.", null);
            }

            // File Size Validation
            if (file.Length > _settings.MaxFileSizeBytes)
            {
                return (false, $"File size exceeds the maximum allowed limit of {_settings.MaxFileSizeBytes / (1024 * 1024)} MB.", null);
            }

            // File Extension Validation
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!_settings.AllowedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                return (false, $"File type '{ext}' is not allowed. Allowed formats: {string.Join(", ", _settings.AllowedExtensions)}.", null);
            }

            // Read Stream & Validate Magic Bytes + Compute SHA-256
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            ms.Seek(0, SeekOrigin.Begin);

            if (!ValidateFileSignature(ms, ext))
            {
                return (false, "File signature verification failed. The file content does not match its extension.", null);
            }

            ms.Seek(0, SeekOrigin.Begin);
            string fileHash = ComputeSha256(ms);
            ms.Seek(0, SeekOrigin.Begin);

            // Resolve Customer Code & Folder Name
            string customerCode = customer["Code"]?.ToString() ?? $"WN{customerId:D5}";
            var existingDocs = await _db.GetCustomerKycDocumentsDbAsync(customerId, includeInactive: true);
            string folderName = existingDocs.FirstOrDefault()?.FolderName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(folderName))
            {
                string shortGuid = Guid.NewGuid().ToString("N")[..12].ToLowerInvariant();
                folderName = $"{customerCode}_{shortGuid}";
            }

            // Construct sanitized unique physical file name
            string fileGuid = Guid.NewGuid().ToString("N")[..12].ToLowerInvariant();
            string sanitizedDocCode = docType.Code.Replace("+", "_");
            string physicalFileName = $"{customerCode}_{sanitizedDocCode}_{fileGuid}{ext}";

            string storedPath = string.Empty;
            try
            {
                // 1. Save file to disk first
                storedPath = await _fileStorage.SaveAsync(folderName, physicalFileName, ms);

                // 2. Perform DB Replace/Insert transaction
                int newDocId = await _db.InsertOrReplaceCustomerKycDocumentDbAsync(
                    customerId,
                    folderName,
                    documentTypeId,
                    slotNo,
                    holderName?.Trim(),
                    storedPath,
                    file.FileName,
                    fileHash,
                    expiryDate,
                    uploadedByUserId
                );

                await NotifyManagerOfUploadAsync(uploadedByUserId, customer, docType.Name, holderName);
                return (true, "Document uploaded successfully.", newDocId);
            }
            catch (Exception ex)
            {
                // If DB fails, delete the newly saved physical file
                if (!string.IsNullOrWhiteSpace(storedPath))
                {
                    await _fileStorage.DeleteAsync(storedPath);
                }
                return (false, $"Upload failed: {ClientError.Message(ex)}", null);
            }
        }

        public async Task<(bool Success, string Message)> VerifyOrRejectDocumentAsync(
            int documentId,
            byte status,
            string? remarks,
            int verifiedByUserId,
            string userRole,
            IReadOnlyCollection<int>? locationIds)
        {
            // Admins and super admins decide any document; a sales manager only their own executives' uploads (below).
            if (!Roles.IsAdminRole(userRole) && !Roles.IsSalesManager(userRole))
            {
                return (false, KycApprovalRules.NotYourExecutive);
            }

            if (status == KycDocumentStatus.Rejected && string.IsNullOrWhiteSpace(remarks))
            {
                return (false, "Remarks are mandatory when rejecting a document.");
            }

            var doc = await _db.GetCustomerKycDocumentByIdDbAsync(documentId);
            if (doc == null)
            {
                return (false, "KYC Document not found.");
            }

            // Location Scoping Check
            if (!await ReachesCustomerAsync(doc.CustomerId, locationIds))
            {
                return (false, "Access denied: Document belongs to a customer outside your assigned location.");
            }

            if (!Roles.IsAdminRole(userRole))
            {
                var map = await _db.GetUserManagerMapAsync(new[] { doc.UploadedBy });
                int? managerId = map != null && map.TryGetValue(doc.UploadedBy, out var m) ? m.ManagerId : null;
                if (!KycApprovalRules.CanDecide(userRole, verifiedByUserId, managerId))
                    return (false, KycApprovalRules.NotYourExecutive);
            }

            await _db.SetCustomerKycDocumentStatusDbAsync(documentId, status, remarks?.Trim(), verifiedByUserId);
            return (true, status == KycDocumentStatus.Verified ? "Document verified successfully." : "Document rejected.");
        }

        public async Task<(Stream? Stream, string ContentType, string FileName, string Error)> DownloadDocumentAsync(
            int documentId,
            IReadOnlyCollection<int>? locationIds)
        {
            var doc = await _db.GetCustomerKycDocumentByIdDbAsync(documentId);
            if (doc == null)
            {
                return (null, string.Empty, string.Empty, "Document not found.");
            }

            // Location Scoping Check
            if (!await ReachesCustomerAsync(doc.CustomerId, locationIds))
            {
                return (null, string.Empty, string.Empty, "Access denied: Customer does not belong to your assigned location.");
            }

            var stream = await _fileStorage.OpenReadAsync(doc.StoredPath);
            if (stream == null)
            {
                return (null, string.Empty, string.Empty, "Physical document file not found on storage.");
            }

            var ext = Path.GetExtension(doc.StoredPath).ToLowerInvariant();
            string contentType = ext switch
            {
                ".pdf" => "application/pdf",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                _ => "application/octet-stream"
            };

            return (stream, contentType, doc.OriginalFileName, string.Empty);
        }

        public async Task<IEnumerable<CustomerKYCDocument>?> GetDocumentHistoryAsync(
            int customerId,
            int documentTypeId,
            byte slotNo,
            IReadOnlyCollection<int>? locationIds)
        {
            if (!await ReachesCustomerAsync(customerId, locationIds)) return null;

            var allDocs = await _db.GetCustomerKycDocumentsDbAsync(customerId, includeInactive: true);
            return allDocs
                .Where(d => d.DocumentTypeId == documentTypeId && d.SlotNo == slotNo)
                .OrderByDescending(d => d.VersionNo);
        }

        /// <summary>
        /// Same rule as [RecordScope] on GET customer/{id}: null <paramref name="locationIds"/> (not location-bound)
        /// reaches every customer; a customer with no location yet (no booking and no location on their user account)
        /// is open to location-bound staff too; otherwise one of the customer's locations (bookings or user account)
        /// must be one of the caller's. A customer tied only to other locations is refused.
        /// </summary>
        private async Task<bool> ReachesCustomerAsync(int customerId, IReadOnlyCollection<int>? locationIds)
        {
            if (locationIds == null) return true;
            var customerLocations = await _scope.GetLocationIdsAsync(RecordKind.Customer, customerId.ToString());
            return customerLocations == null || customerLocations.Count == 0 || customerLocations.Any(locationIds.Contains);
        }

        #region Helper Validation & Solvers

        private static bool ValidateFileSignature(Stream stream, string extension)
        {
            byte[] header = new byte[8];
            int read = stream.Read(header, 0, header.Length);
            if (read < 3) return false;

            return extension switch
            {
                ".pdf" => header[0] == 0x25 && header[1] == 0x50 && header[2] == 0x44 && header[3] == 0x46, // %PDF
                ".jpg" or ".jpeg" => header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,           // JPEG SOI
                ".png" => header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47, // PNG header
                _ => false
            };
        }

        private static string ComputeSha256(Stream stream)
        {
            using var sha256 = SHA256.Create();
            byte[] hashBytes = sha256.ComputeHash(stream);
            var sb = new StringBuilder(64);
            foreach (var b in hashBytes)
            {
                sb.Append(b.ToString("x2"));
            }
            return sb.ToString();
        }

        private static List<KycDocumentTypeDropdownOption> BuildDropdownOptions(
            List<KYCDocumentType> activeDocTypes,
            List<CustomerKYCDocument> uploadedDocs,
            string category)
        {
            var options = new List<KycDocumentTypeDropdownOption>();
            var groupedTypes = activeDocTypes.Where(t => !string.IsNullOrWhiteSpace(t.GroupCode)).GroupBy(t => t.GroupCode!);

            // Map each active document type
            foreach (var type in activeDocTypes.OrderBy(t => t.SortOrder))
            {
                byte req = category == CustomerCategory.Individual ? type.IndividualRequirement : type.BusinessRequirement;
                bool isRequired = req == KycRequirementLevel.Required;

                string displayLabel = type.Name;
                if (!string.IsNullOrWhiteSpace(type.GroupCode))
                {
                    // Generic label generation from alternative codes within the group
                    var groupPeers = activeDocTypes.Where(t => t.GroupCode == type.GroupCode).ToList();
                    var distinctAlts = groupPeers.Select(p => p.AlternativeCode).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct().ToList();
                    if (distinctAlts.Count > 1)
                    {
                        displayLabel = $"{type.Name} — {type.GroupCode}: {string.Join(" or ", distinctAlts)}";
                    }
                }

                bool alreadyUploaded = !type.AllowMultiple && uploadedDocs.Any(d => d.DocumentTypeId == type.Id && d.IsActive);
                if (alreadyUploaded)
                {
                    displayLabel += " (uploaded — replace)";
                }

                var existingDoc = uploadedDocs.FirstOrDefault(d => d.DocumentTypeId == type.Id && d.IsActive);

                options.Add(new KycDocumentTypeDropdownOption
                {
                    Id = type.Id,
                    Code = type.Code,
                    Name = type.Name,
                    DisplayLabel = displayLabel,
                    GroupCode = type.GroupCode,
                    AlternativeCode = type.AlternativeCode,
                    AllowMultiple = type.AllowMultiple,
                    RequiresHolderName = type.RequiresHolderName,
                    RequiresExpiry = type.RequiresExpiry,
                    IsRequired = isRequired,
                    IsUploaded = alreadyUploaded,
                    ExistingDocumentId = existingDoc?.Id,
                    SortOrder = type.SortOrder
                });
            }

            return options;
        }

        private static List<KycPersonSlotOption> BuildPersonSlots(List<CustomerKYCDocument> uploadedDocs)
        {
            var slots = new List<KycPersonSlotOption>();
            var personGroups = uploadedDocs
                .Where(d => d.AllowMultiple)
                .GroupBy(d => d.SlotNo)
                .OrderBy(g => g.Key);

            foreach (var g in personGroups)
            {
                string holderName = g.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.HolderName))?.HolderName ?? $"Person #{g.Key}";
                slots.Add(new KycPersonSlotOption
                {
                    SlotNo = g.Key,
                    DisplayName = $"Person {g.Key}: {holderName}",
                    HolderName = holderName
                });
            }

            return slots;
        }

        private static List<KycChecklistGroupViewModel> BuildChecklist(
            List<KYCDocumentType> activeDocTypes,
            List<CustomerKYCDocument> uploadedDocs,
            string category)
        {
            var checklist = new List<KycChecklistGroupViewModel>();

            // 1. Ungrouped Required & Optional Types
            var ungroupedTypes = activeDocTypes.Where(t => string.IsNullOrWhiteSpace(t.GroupCode)).OrderBy(t => t.SortOrder);
            foreach (var type in ungroupedTypes)
            {
                byte req = category == CustomerCategory.Individual ? type.IndividualRequirement : type.BusinessRequirement;
                var doc = uploadedDocs.FirstOrDefault(d => d.DocumentTypeId == type.Id && d.IsActive);

                bool isUploaded = doc != null;
                bool isRequired = req == KycRequirementLevel.Required;

                checklist.Add(new KycChecklistGroupViewModel
                {
                    GroupCode = null,
                    Title = type.Name + (isRequired ? " (Required)" : " (Optional)"),
                    IsRequired = isRequired,
                    IsSatisfied = isUploaded || !isRequired,
                    StatusSummary = isUploaded ? $"Uploaded ({KycDocumentStatus.GetLabel(doc!.Status)})" : (isRequired ? "Missing" : "Optional"),
                    Items = new List<KycChecklistItemViewModel>
                    {
                        new KycChecklistItemViewModel
                        {
                            DocumentTypeId = type.Id,
                            Code = type.Code,
                            Name = type.Name,
                            RequirementLevel = req,
                            IsUploaded = isUploaded,
                            Status = doc?.Status,
                            StatusLabel = doc != null ? KycDocumentStatus.GetLabel(doc.Status) : "Missing",
                            StatusBadgeClass = doc != null ? KycDocumentStatus.GetBadgeClass(doc.Status) : "badge-secondary",
                            DocumentId = doc?.Id,
                            SlotNo = doc?.SlotNo ?? 1,
                            HolderName = doc?.HolderName,
                            ExpiryDate = doc?.ExpiryDate
                        }
                    }
                });
            }

            // 2. Grouped Either/Or Types (Generic solver)
            var groups = activeDocTypes.Where(t => !string.IsNullOrWhiteSpace(t.GroupCode)).GroupBy(t => t.GroupCode!);
            foreach (var grp in groups)
            {
                var groupTypes = grp.OrderBy(t => t.SortOrder).ToList();
                bool isGroupRequired = groupTypes.Any(t => (category == CustomerCategory.Individual ? t.IndividualRequirement : t.BusinessRequirement) == KycRequirementLevel.Required);
                bool allowMultiple = groupTypes.Any(t => t.AllowMultiple);

                var distinctAlts = groupTypes.Select(t => t.AlternativeCode).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct().ToList();
                string groupTitle = $"{grp.Key}: {string.Join(" or ", distinctAlts)}" + (isGroupRequired ? " (Required)" : " (Optional)");

                bool isGroupSatisfied = false;
                string statusSummary = "";

                if (!allowMultiple)
                {
                    // Single slot evaluation
                    var satisfiedAlts = new List<string>();
                    var partialSummaries = new List<string>();

                    foreach (var alt in distinctAlts)
                    {
                        var altTypes = groupTypes.Where(t => t.AlternativeCode == alt).ToList();
                        var uploadedAltDocs = altTypes.Where(t => uploadedDocs.Any(d => d.DocumentTypeId == t.Id && d.IsActive)).ToList();

                        if (uploadedAltDocs.Count == altTypes.Count)
                        {
                            satisfiedAlts.Add(alt!);
                        }
                        else if (uploadedAltDocs.Count > 0)
                        {
                            var missingNames = altTypes.Except(uploadedAltDocs).Select(t => t.Name);
                            var uploadedNames = uploadedAltDocs.Select(t => t.Name);
                            partialSummaries.Add($"{string.Join(" & ", uploadedNames)} uploaded, {string.Join(" & ", missingNames)} missing");
                        }
                    }

                    if (satisfiedAlts.Count > 0)
                    {
                        isGroupSatisfied = true;
                        statusSummary = $"Satisfied via {string.Join(" / ", satisfiedAlts)}";
                    }
                    else if (partialSummaries.Count > 0)
                    {
                        statusSummary = string.Join("; ", partialSummaries);
                    }
                    else
                    {
                        statusSummary = isGroupRequired ? "Missing" : "Optional";
                    }
                }
                else
                {
                    // Multi-slot person evaluation (SlotNo)
                    var distinctSlots = uploadedDocs.Where(d => groupTypes.Any(t => t.Id == d.DocumentTypeId) && d.IsActive).Select(d => d.SlotNo).Distinct().ToList();
                    var satisfiedPersons = new List<string>();
                    var partialSummaries = new List<string>();

                    foreach (var slot in distinctSlots)
                    {
                        var slotDocs = uploadedDocs.Where(d => d.SlotNo == slot && d.IsActive).ToList();
                        string personLabel = slotDocs.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.HolderName))?.HolderName ?? $"Person #{slot}";

                        foreach (var alt in distinctAlts)
                        {
                            var altTypes = groupTypes.Where(t => t.AlternativeCode == alt).ToList();
                            var uploadedForAlt = altTypes.Where(t => slotDocs.Any(d => d.DocumentTypeId == t.Id)).ToList();

                            if (uploadedForAlt.Count == altTypes.Count)
                            {
                                satisfiedPersons.Add($"{personLabel} ({alt})");
                            }
                            else if (uploadedForAlt.Count > 0)
                            {
                                var missing = altTypes.Except(uploadedForAlt).Select(t => t.Name);
                                partialSummaries.Add($"{personLabel}: {string.Join(" & ", missing)} missing");
                            }
                        }
                    }

                    if (satisfiedPersons.Count > 0)
                    {
                        isGroupSatisfied = true;
                        statusSummary = $"Satisfied: {string.Join(", ", satisfiedPersons)}";
                    }
                    else if (partialSummaries.Count > 0)
                    {
                        statusSummary = string.Join("; ", partialSummaries);
                    }
                    else
                    {
                        statusSummary = isGroupRequired ? "Missing (At least 1 person required)" : "Optional";
                    }
                }

                var items = new List<KycChecklistItemViewModel>();
                foreach (var type in groupTypes)
                {
                    var matchingDocs = uploadedDocs.Where(d => d.DocumentTypeId == type.Id && d.IsActive).ToList();
                    byte req = category == CustomerCategory.Individual ? type.IndividualRequirement : type.BusinessRequirement;

                    if (matchingDocs.Count > 0)
                    {
                        foreach (var d in matchingDocs)
                        {
                            items.Add(new KycChecklistItemViewModel
                            {
                                DocumentTypeId = type.Id,
                                Code = type.Code,
                                Name = type.Name + (!string.IsNullOrWhiteSpace(d.HolderName) ? $" ({d.HolderName})" : ""),
                                RequirementLevel = req,
                                IsUploaded = true,
                                Status = d.Status,
                                StatusLabel = KycDocumentStatus.GetLabel(d.Status),
                                StatusBadgeClass = KycDocumentStatus.GetBadgeClass(d.Status),
                                DocumentId = d.Id,
                                SlotNo = d.SlotNo,
                                HolderName = d.HolderName,
                                ExpiryDate = d.ExpiryDate
                            });
                        }
                    }
                    else
                    {
                        items.Add(new KycChecklistItemViewModel
                        {
                            DocumentTypeId = type.Id,
                            Code = type.Code,
                            Name = type.Name,
                            RequirementLevel = req,
                            IsUploaded = false,
                            Status = null,
                            StatusLabel = "Missing",
                            StatusBadgeClass = "badge-secondary",
                            DocumentId = null,
                            SlotNo = 1,
                            HolderName = null,
                            ExpiryDate = null
                        });
                    }
                }

                checklist.Add(new KycChecklistGroupViewModel
                {
                    GroupCode = grp.Key,
                    Title = groupTitle,
                    IsRequired = isGroupRequired,
                    IsSatisfied = isGroupSatisfied || !isGroupRequired,
                    StatusSummary = statusSummary,
                    Items = items
                });
            }

            return checklist;
        }

        private async Task<List<int>> VerifiableDocumentIdsAsync(List<CustomerKYCDocument> docs, string? callerRole, int? callerUserId)
        {
            if (Roles.IsAdminRole(callerRole ?? "")) return docs.Select(d => d.Id).ToList();
            if (!Roles.IsSalesManager(callerRole) || callerUserId is not > 0 || docs.Count == 0) return new List<int>();
            var map = await _db.GetUserManagerMapAsync(docs.Select(d => d.UploadedBy).Distinct().ToList())
                      ?? new Dictionary<int, (int? ManagerId, string? ManagerName)>();
            return docs.Where(d => KycApprovalRules.CanDecide(callerRole, callerUserId,
                                       map.TryGetValue(d.UploadedBy, out var m) ? m.ManagerId : null))
                       .Select(d => d.Id).ToList();
        }

        /// <summary>
        /// Tells the uploader's sales manager (in the app and by e-mail) that a KYC document waits for their approval. Nothing when
        /// the uploader has no manager (admins, customers). Never fails the upload.
        /// </summary>
        private async Task NotifyManagerOfUploadAsync(int uploaderId, IDictionary<string, object?> customer, string docName, string? holderName)
        {
            try
            {
                var map = await _db.GetUserManagerMapAsync(new[] { uploaderId });
                if (map == null || !map.TryGetValue(uploaderId, out var mgr) || mgr.ManagerId is not > 0) return;
                int managerId = mgr.ManagerId.Value;

                var uploader = await _db.GetUserByIdAsync(uploaderId);
                string exec = NameOf(uploader) ?? "A sales executive";
                string custName = customer.TryGetValue("FullName", out var fn) && fn != null ? fn.ToString()! : "a customer";
                string custCode = customer.TryGetValue("Code", out var cc) && cc != null ? cc.ToString()! : "";
                string custRef = customer.TryGetValue("IdGUID", out var g) && g != null ? g.ToString()!
                               : customer.TryGetValue("Id", out var id) ? id?.ToString() ?? "" : "";
                string doc = string.IsNullOrWhiteSpace(holderName) ? docName : $"{docName} ({holderName.Trim()})";
                string title = $"KYC document for {custName} needs your approval";
                string body = $"{exec} uploaded {doc} for {custName}{(custCode.Length > 0 ? " (" + custCode + ")" : "")}. Open the KYC Portal to verify or reject it.";
                string link = ApprovalEmail.BaseUrl(_config?["Approvals:CmsBaseUrl"]) + "/admin/kyc/" + Uri.EscapeDataString(custRef);

                if (_announcements != null)
                {
                    try
                    {
                        await _announcements.CreateAnnouncementAsync(new CreateAnnouncementRequest
                        {
                            Title = title, Body = body, Type = "Alert", TargetScope = "CustomList", CustomUserIds = new List<int> { managerId }
                        }, uploaderId);
                    }
                    catch (Exception) { /* the in-app alert is best effort */ }
                }

                if (_email != null)
                {
                    var manager = await _db.GetUserByIdAsync(managerId);
                    var to = manager != null && manager.TryGetValue("Email", out var em) ? em?.ToString() : null;
                    if (!string.IsNullOrWhiteSpace(to))
                    {
                        string html = $"<div style='font-family:Arial,sans-serif;max-width:600px'><h2>{E(title)}</h2><p>{E(body)}</p>" +
                                      $"<p><a href='{E(link)}'>Open the customer's KYC</a></p></div>";
                        await _email.SendTypedEmailAsync(EmailTypes.KycApproval, to, $"[WorkNest] {title}", html, "WorkNest");
                    }
                }
            }
            catch (Exception) { /* notifications never fail the upload */ }
        }

        private static string? NameOf(IDictionary<string, object?>? user)
        {
            if (user == null) return null;
            foreach (var key in new[] { "FullName", "Name" })
                if (user.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v?.ToString())) return v!.ToString();
            var first = user.TryGetValue("FirstName", out var f) ? f?.ToString() : null;
            var last = user.TryGetValue("LastName", out var l) ? l?.ToString() : null;
            var both = $"{first} {last}".Trim();
            return both.Length > 0 ? both : null;
        }

        private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

        private static (int Percentage, string Status) EvaluateCustomerCompleteness(
            string category,
            IEnumerable<KYCDocumentType> activeTypes,
            IEnumerable<CustomerKYCDocument> uploadedDocs)
        {
            var docsList = uploadedDocs.ToList();
            var applicableTypes = activeTypes.Where(t => (category == CustomerCategory.Individual ? t.IndividualRequirement : t.BusinessRequirement) > 0).ToList();
            if (applicableTypes.Count == 0) return (100, "Complete");

            // Required Ungrouped Types
            var requiredUngrouped = applicableTypes.Where(t => string.IsNullOrWhiteSpace(t.GroupCode) && (category == CustomerCategory.Individual ? t.IndividualRequirement : t.BusinessRequirement) == KycRequirementLevel.Required).ToList();
            int totalChecklistUnits = requiredUngrouped.Count;
            int satisfiedUnits = 0;

            foreach (var type in requiredUngrouped)
            {
                if (docsList.Any(d => d.DocumentTypeId == type.Id && d.IsActive))
                {
                    satisfiedUnits++;
                }
            }

            // Required Grouped Types
            var requiredGroups = applicableTypes.Where(t => !string.IsNullOrWhiteSpace(t.GroupCode) && (category == CustomerCategory.Individual ? t.IndividualRequirement : t.BusinessRequirement) == KycRequirementLevel.Required).GroupBy(t => t.GroupCode!).ToList();

            totalChecklistUnits += requiredGroups.Count;

            foreach (var grp in requiredGroups)
            {
                var groupTypes = grp.ToList();
                bool allowMultiple = groupTypes.Any(t => t.AllowMultiple);
                var distinctAlts = groupTypes.Select(t => t.AlternativeCode).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct().ToList();

                bool satisfied = false;
                if (!allowMultiple)
                {
                    foreach (var alt in distinctAlts)
                    {
                        var altTypes = groupTypes.Where(t => t.AlternativeCode == alt).ToList();
                        if (altTypes.All(t => docsList.Any(d => d.DocumentTypeId == t.Id && d.IsActive)))
                        {
                            satisfied = true;
                            break;
                        }
                    }
                }
                else
                {
                    var distinctSlots = docsList.Where(d => groupTypes.Any(t => t.Id == d.DocumentTypeId) && d.IsActive).Select(d => d.SlotNo).Distinct().ToList();
                    foreach (var slot in distinctSlots)
                    {
                        var slotDocs = docsList.Where(d => d.SlotNo == slot && d.IsActive).ToList();
                        foreach (var alt in distinctAlts)
                        {
                            var altTypes = groupTypes.Where(t => t.AlternativeCode == alt).ToList();
                            if (altTypes.All(t => slotDocs.Any(d => d.DocumentTypeId == t.Id)))
                            {
                                satisfied = true;
                                break;
                            }
                        }
                        if (satisfied) break;
                    }
                }

                if (satisfied)
                {
                    satisfiedUnits++;
                }
            }

            if (totalChecklistUnits == 0)
            {
                return (docsList.Count > 0 ? 100 : 0, docsList.Count > 0 ? "Complete" : "Incomplete");
            }

            int percent = (int)Math.Round((double)satisfiedUnits / totalChecklistUnits * 100.0);
            string status = percent >= 100 ? "Complete" : "Incomplete";

            return (percent, status);
        }

        #endregion
    }
}
