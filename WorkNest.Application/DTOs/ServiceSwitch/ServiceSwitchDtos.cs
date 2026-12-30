namespace WorkNest.Application.DTOs.ServiceSwitch
{
    /// <summary>
    /// One background service as GET api/admin/services lists it (the CMS Background Services page reads exactly these
    /// camelCase fields): name, displayName, description, isEnabled, configKey, configEnabled, running, updatedBy, updatedAt.
    /// </summary>
    public sealed class ServiceSwitchState
    {
        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        /// <summary>The database switch (dbo.WN_ServiceSwitches.IsEnabled); true when the service has no row.</summary>
        public bool IsEnabled { get; set; } = true;
        /// <summary>The appsettings flag that can also turn the service off on this server (null = none).</summary>
        public string? ConfigKey { get; set; }
        /// <summary>That flag on this server: true when the service has no flag.</summary>
        public bool ConfigEnabled { get; set; } = true;
        /// <summary>The service does its work: switched on and not off in appsettings.</summary>
        public bool Running => IsEnabled && ConfigEnabled;
        /// <summary>Who changed the switch last (e-mail); null = never changed.</summary>
        public string? UpdatedBy { get; set; }
        /// <summary>When it was changed last, UTC (JSON "...Z"); null when the service has no row.</summary>
        public DateTime? UpdatedAt { get; set; }
        /// <summary>The service's number setting (e.g. days before blocking); null = not set or the service has none.</summary>
        public int? SettingValue { get; set; }
        /// <summary>What the number means, as the CMS labels it; null = the service has no number setting.</summary>
        public string? SettingLabel { get; set; }
        public int? SettingMin { get; set; }
        public int? SettingMax { get; set; }
    }

    /// <summary>A row of dbo.WN_ServiceSwitches (dbo.WN_ServiceSwitches_GetAll / _Set).</summary>
    public sealed class ServiceSwitchRow
    {
        public string ServiceName { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        /// <summary>AUD_07: the switch's number setting; null = none (or AUD_07 not run).</summary>
        public int? SettingValue { get; set; }
        public string? UpdatedBy { get; set; }
        /// <summary>UTC (DateTimeKind.Utc).</summary>
        public DateTime? UpdatedAt { get; set; }
    }

    /// <summary>Body of POST api/admin/services/{name}: { "isEnabled": true | false }.</summary>
    public sealed class ServiceSwitchRequest
    {
        public bool? IsEnabled { get; set; }
    }

    /// <summary>Body of POST api/admin/services/{name}/value: { "value": 3 }.</summary>
    public sealed class ServiceSwitchValueRequest
    {
        public int? Value { get; set; }
    }

    /// <summary>A rule of the switches was broken (e.g. a number out of range, or turning on with no number set): HTTP 400 with the message.</summary>
    public sealed class ServiceSwitchRuleException : Exception
    {
        public ServiceSwitchRuleException(string message) : base(message) { }
    }
}
