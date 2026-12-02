using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WorkNest.API.Controllers;
using WorkNest.Application.DTOs.PartnerOffers;
using WorkNest.Infrastructure.ExternalServices.FileStorage;

namespace WorkNest.Tests
{
    public class PartnerOffersTests
    {
        private static PartnerOfferSaveRequest Valid() => new()
        {
            CompanyName = "  Acme Gym ",
            DiscountTag = "20% OFF",
            WebsiteUrl = "https://acme.example/offers",
            ValidFrom = "2026-12-01",
            ValidTo = "2026-12-31",
            AppliesToAllLocations = false,
            LocationIds = new List<int> { 3, 3, 5 }
        };

        [Fact]
        public void ValidateTrimsAndKeepsTheValues()
        {
            var (cmd, error) = PartnerOffersAdminController.Validate(Valid());
            Assert.Null(error);
            Assert.NotNull(cmd);
            Assert.Equal("Acme Gym", cmd!.CompanyName);
            Assert.Equal(new DateTime(2026, 12, 1), cmd.ValidFrom);
            Assert.Equal(new[] { 3, 5 }, cmd.LocationIds);
            Assert.Null(cmd.ShortDescription);
        }

        [Theory]
        [InlineData("company")]
        [InlineData("tag")]
        [InlineData("dates")]
        [InlineData("url-scheme")]
        [InlineData("url-relative")]
        [InlineData("bad-date")]
        [InlineData("long-company")]
        [InlineData("bad-location")]
        public void ValidateRefusesBadInput(string what)
        {
            var r = Valid();
            switch (what)
            {
                case "company": r.CompanyName = "   "; break;
                case "tag": r.DiscountTag = null; break;
                case "dates": r.ValidFrom = "2027-01-01"; break;
                case "url-scheme": r.WebsiteUrl = "javascript:alert(1)"; break;
                case "url-relative": r.WebsiteUrl = "/offers"; break;
                case "bad-date": r.ValidTo = "31/12/2026"; break;
                case "long-company": r.CompanyName = new string('x', 151); break;
                case "bad-location": r.LocationIds = new List<int> { 0 }; break;
            }
            var (cmd, error) = PartnerOffersAdminController.Validate(r);
            Assert.Null(cmd);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void ValidateKeepsValidAtTrimmedAndRefusesLongText()
        {
            var r = Valid();
            r.ValidAt = "  I-8 outlet ";
            var (cmd, error) = PartnerOffersAdminController.Validate(r);
            Assert.Null(error);
            Assert.Equal("I-8 outlet", cmd!.ValidAt);

            r.ValidAt = "   ";
            Assert.Null(PartnerOffersAdminController.Validate(r).Command!.ValidAt);

            r.ValidAt = new string('x', 151);
            Assert.Null(PartnerOffersAdminController.Validate(r).Command);
        }

        [Fact]
        public void ValidateAllowsOpenEndedDatesAndNoWebsite()
        {
            var r = Valid();
            r.ValidFrom = null; r.ValidTo = ""; r.WebsiteUrl = " ";
            var (cmd, error) = PartnerOffersAdminController.Validate(r);
            Assert.Null(error);
            Assert.Null(cmd!.ValidFrom);
            Assert.Null(cmd.ValidTo);
            Assert.Null(cmd.WebsiteUrl);
        }

        [Theory]
        [InlineData("general", false)]
        [InlineData("General", false)]
        [InlineData("general_user", false)]
        [InlineData("customer", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("super_admin", true)]
        [InlineData("SuperAdmin", true)]
        [InlineData("admin", true)]
        [InlineData("sales_executive", true)]
        [InlineData("receptionist", true)]
        [InlineData("ceo", true)]
        public void CustomerEndpointTreatsEveryNonStaffRoleAsCustomer(string? role, bool staff)
        {
            Assert.Equal(staff, PartnerOffersController.IsStaffRole(role));
        }

        [Fact]
        public void DetectImageExtensionReadsTheFileContent()
        {
            Assert.Equal(".jpg", PartnerOffersAdminController.DetectImageExtension(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }));
            Assert.Equal(".png", PartnerOffersAdminController.DetectImageExtension(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
            Assert.Equal(".webp", PartnerOffersAdminController.DetectImageExtension("RIFF\0\0\0\0WEBPVP8 "u8.ToArray()));
            Assert.Null(PartnerOffersAdminController.DetectImageExtension("GIF89a........"u8.ToArray()));
            Assert.Null(PartnerOffersAdminController.DetectImageExtension("<svg xmlns=..."u8.ToArray()));
            Assert.Null(PartnerOffersAdminController.DetectImageExtension(Array.Empty<byte>()));
        }

        [Fact]
        public async Task ImageStorageSavesUnderOffersAndDeletesOnlyItsOwnFiles()
        {
            var root = Path.Combine(Path.GetTempPath(), "wn-po-" + Guid.NewGuid().ToString("N"));
            var webRoot = Path.Combine(root, "wwwroot");
            Directory.CreateDirectory(webRoot);
            var outside = Path.Combine(webRoot, "keep.txt");
            File.WriteAllText(outside, "keep");
            try
            {
                var env = new Mock<IWebHostEnvironment>();
                env.SetupGet(e => e.WebRootPath).Returns(webRoot);
                env.SetupGet(e => e.ContentRootPath).Returns(root);
                var storage = new LocalPartnerOfferImageStorage(env.Object, NullLogger<LocalPartnerOfferImageStorage>.Instance);

                var path = await storage.SaveAsync(new MemoryStream(new byte[] { 1, 2, 3 }), ".png");
                Assert.StartsWith("Offers/", path);
                Assert.EndsWith(".png", path);
                var full = Path.Combine(webRoot, path.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(full));

                storage.Delete("../keep.txt");
                storage.Delete("Offers/../keep.txt");
                storage.Delete("keep.txt");
                Assert.True(File.Exists(outside));

                storage.Delete(path);
                Assert.False(File.Exists(full));
                storage.Delete(path);   // already gone: no error
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
