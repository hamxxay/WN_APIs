using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.HikDevice;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// SQL used by the Hikvision sync jobs (port of HIK_Access-Control scheduler.js / sync.js / machineCache.js).
    /// Reads and writes only WN_HIK_* objects, plus read-only WN_Bookings for booking renewals.
    /// Rows are case-insensitive dictionaries, as the HIK procedures return them.
    /// </summary>
    public interface IHikSyncRepository
    {
        // Devices, log, settings
        Task<List<HikSyncDevice>> GetAllDevicesAsync();
        /// <summary>The machine event codes and what they mean (HIK_EVT_01); empty before that script has run.</summary>
        Task<List<HikEventCategory>> GetEventCategoriesAsync();
        Task<HikSyncDevice?> GetDeviceAsync(int id);
        /// <summary>Saves online / offline; model and serial (from the machine's deviceInfo) only when given.</summary>
        Task SetDeviceOnlineAsync(int deviceId, bool online, string? model = null, string? serial = null);

        // Machine management from the CMS (HIK_DEV_01 procedures). They throw HikDeviceManagementNotInstalledException
        // before HIK_DEV_01 has run (SQL error 2812 / 208).
        Task<HikDeviceDetailDto?> GetDeviceDetailAsync(int id);
        Task<List<HikDeviceGroupDto>> GetDeviceGroupsAsync();
        /// <summary>Result: Added | Duplicate | BadLocation, with the machine's Id (the existing one on Duplicate).</summary>
        Task<(string Result, int? Id)> AddDeviceAsync(HikDeviceSaveRequest request, int port);
        /// <summary>Result: Updated | NotFound | Duplicate | BadLocation.</summary>
        Task<(string Result, int? Id)> UpdateDeviceAsync(int id, HikDeviceSaveRequest request);
        /// <summary>Result: Deleted | NotFound, with the machine's name.</summary>
        Task<(string Result, string? Name)> DeleteDeviceAsync(int id);

        Task LogAsync(int? employeeId, int? deviceId, string action, bool ok, string? detail);
        Task<string?> GetSettingAsync(string key);
        Task SetSettingAsync(string key, string value);

        // Employees / grants
        Task<List<IDictionary<string, object?>>> RunExpiryAsync(string nowLocalIso);
        Task<IDictionary<string, object?>?> GetEmployeeAsync(int employeeId);
        Task<List<IDictionary<string, object?>>> GetGrantsForEmployeeAsync(int employeeId);
        Task DeleteGrantsForEmployeeAsync(int employeeId);
        Task DeleteGrantAsync(int grantId);
        Task SetGrantStateAsync(int grantId, string state, string? error);
        Task<List<int>> GetPendingGrantEmployeeIdsAsync();
        Task<int> CountPendingGrantsAsync();

        // Machine snapshots (WN_HIK_DevCache)
        Task<List<HikDevCacheRow>> GetSnapshotsAsync();
        Task<HikDevCacheRow?> GetSnapshotAsync(int deviceId);
        Task SaveSnapshotAsync(int deviceId, bool cards, string json);
        Task InvalidateSnapshotsAsync(int? deviceId);

        // Events
        Task<(long LastSerial, string? LastTime)> GetLastEventAsync(int deviceId);
        /// <summary>false when the event is already archived (duplicate serial).</summary>
        Task<bool> TryInsertEventAsync(int deviceId, string deviceName, string? employeeNo, string? name, string? cardNo,
            int? accessEvent, string accessEventDetails, long? machineEventNo, DateTime eventTime);
        /// <summary>Deletes events older than <paramref name="before"/> (at most 50,000 per call); returns how many. HIK_EVT_01.</summary>
        Task<int> PurgeEventsAsync(DateTime before);

        // Queued operations
        Task<List<IDictionary<string, object?>>> GetPendingOpsAsync(int top);
        Task DeletePendingOpAsync(int id);
        Task FailPendingOpAsync(int id, string error);

        // Credential vaults
        Task<List<HikFingerprintTemplate>> GetFpTemplatesAsync(string employeeNo, string name);
        Task SaveFpTemplateAsync(string employeeNo, string name, int fingerNo, string template);
        Task<string?> GetFaceTemplateAsync(string employeeNo, string name);
        Task SaveFaceTemplateAsync(string employeeNo, string name, string modelData);
        Task<HashSet<string>> GetFaceVaultKeysAsync();

        // WN_HIK_Users rebuild
        Task<List<HikUserMeta>> GetUserMetaAsync();
        Task RebuildUsersAsync(IReadOnlyList<HikUserRow> rows);

        // Card grant mirroring
        Task<List<(int Id, string CardNo)>> GetActiveCardEmployeesAsync();
        Task UpdateCardHolderAsync(int id, string? employeeName, string? employeeNo);
        Task InsertSyncedGrantAsync(int employeeId, int deviceId);

        // Booking renewals (WNB- attendees)
        Task<List<string>> GetBookingRefsAsync();
        Task<IDictionary<string, object?>?> GetBookingAsync(int bookingId);
        Task<List<(int Id, string? ValidEnd)>> GetAttendeesByRefAsync(string bookingRef);
        Task<IDictionary<string, object?>?> GetNextBookingAsync(int oldId, string? customerCode, int spaceId, DateTime oldEnd);
        Task<bool> RefHasAttendeesAsync(string bookingRef);
        Task RetargetVisitorsAsync(string fromRef, string toRef, string newEndLocalIso);
        Task ResetGrantsToPendingAsync(int employeeId);
    }

    public class HikDevCacheRow
    {
        public int DeviceId { get; set; }
        public string? Users { get; set; }
        public DateTime? UsersAt { get; set; }
        public string? Cards { get; set; }
        public DateTime? CardsAt { get; set; }
    }

    public class HikUserMeta
    {
        public string EmployeeNo { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Cnic { get; set; }
        public int? TagId { get; set; }
    }

    public class HikUserRow
    {
        public string EmployeeNo { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Room { get; set; }
        public string? Role { get; set; }
        public string Machines { get; set; } = "[]";
        public int MachineCount { get; set; }
        public string? Cnic { get; set; }
        public int? TagId { get; set; }
    }
}
