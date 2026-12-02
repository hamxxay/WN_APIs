using System;
using System.Collections.Generic;

namespace WorkNest.Application.DTOs.PartnerOffers
{
    /// <summary>
    /// A partner offer as a signed-in customer sees it (dbo.WN_PartnerOffers_GetForCustomer, script
    /// Database/PartnerOffers/WN_PartnerOffers_Setup.sql). Card and dialog fields only.
    /// </summary>
    public class PartnerOfferCustomerDto
    {
        public int Id { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public string DiscountTag { get; set; } = string.Empty;
        public string? ShortDescription { get; set; }
        public string? FullDetails { get; set; }
        public string? TermsAndConditions { get; set; }
        public string? HowToClaim { get; set; }
        public string? WebsiteUrl { get; set; }
        /// <summary>Logo file name, e.g. "3f2c....webp", served by GET api/partner-offers/images/{name}. Null = no image.</summary>
        public string? ImagePath { get; set; }
        /// <summary>Where the partner honours the offer, e.g. "I-8 outlet", "All branches". Null = not stated.</summary>
        public string? ValidAt { get; set; }
        /// <summary>"yyyy-MM-dd" or null (no start / no end).</summary>
        public string? ValidFrom { get; set; }
        public string? ValidTo { get; set; }
    }

    /// <summary>A location an offer is for.</summary>
    public class PartnerOfferLocationDto
    {
        public int LocationId { get; set; }
        public string? LocationName { get; set; }
    }

    /// <summary>A partner offer on the admin page (dbo.WN_PartnerOffers_GetAdminList / _GetById).</summary>
    public class PartnerOfferAdminDto : PartnerOfferCustomerDto
    {
        public bool AppliesToAllLocations { get; set; }
        public bool IsActive { get; set; }
        public int DisplayOrder { get; set; }
        public DateTime? CreatedAt { get; set; }
        public int? CreatedBy { get; set; }
        public string? CreatedByName { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public int? UpdatedBy { get; set; }
        public string? UpdatedByName { get; set; }
        public List<PartnerOfferLocationDto> Locations { get; set; } = new();
    }

    /// <summary>Body of POST api/admin/partner-offers and PUT api/admin/partner-offers/{id}. Dates are "yyyy-MM-dd" or empty.</summary>
    public class PartnerOfferSaveRequest
    {
        public string? CompanyName { get; set; }
        public string? DiscountTag { get; set; }
        public string? ShortDescription { get; set; }
        public string? FullDetails { get; set; }
        public string? TermsAndConditions { get; set; }
        public string? HowToClaim { get; set; }
        public string? WebsiteUrl { get; set; }
        /// <summary>Where the partner honours the offer, e.g. "I-8 outlet". Optional, at most 150 characters.</summary>
        public string? ValidAt { get; set; }
        public string? ValidFrom { get; set; }
        public string? ValidTo { get; set; }
        public bool AppliesToAllLocations { get; set; } = true;
        public bool IsActive { get; set; } = true;
        /// <summary>Used only when <see cref="AppliesToAllLocations"/> is false. A sales executive's offers always use this list.</summary>
        public List<int>? LocationIds { get; set; }
    }

    /// <summary>Body of PATCH api/admin/partner-offers/{id}/active.</summary>
    public class PartnerOfferSetActiveRequest
    {
        public bool IsActive { get; set; }
    }

    /// <summary>Body of PUT api/admin/partner-offers/order: the offers in their new order (first = shown first).</summary>
    public class PartnerOfferReorderRequest
    {
        public List<PartnerOfferOrderItem>? Items { get; set; }
    }

    public class PartnerOfferOrderItem
    {
        public int OfferId { get; set; }
        public int DisplayOrder { get; set; }
    }
}
