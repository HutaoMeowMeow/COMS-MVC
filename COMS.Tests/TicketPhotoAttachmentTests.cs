using System.Security.Claims;
using COMS_MVC.Controllers;
using COMS_MVC.Data;
using COMS_MVC.Models;
using COMS_MVC.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace COMS.Tests;

/// <summary>
/// CustomerService/Create is text-only (no photo upload). Photos already stored
/// on older tickets stay viewable by the owner and staff only.
/// </summary>
public sealed class TicketPhotoAttachmentTests : IDisposable
{
    private sealed class FakeLookups : ILookupService
    {
        public Task<List<string>> GetValuesAsync(string category) => Task.FromResult(new List<string>());
        public Task<List<LookupOption>> GetOptionsAsync(string category) => Task.FromResult(new List<LookupOption>());
        public Task<bool> IsValidAsync(string category, string? value) => Task.FromResult(true);
        public void Invalidate(string? category = null) { }
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object?> LoadTempData(HttpContext context) => new Dictionary<string, object?>();
        public void SaveTempData(HttpContext context, IDictionary<string, object?> values) { }
    }

    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly ApplicationDbContext _db;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coms-ticket-photo-" + Guid.NewGuid().ToString("N"));
    private readonly FakeWebHostEnvironment _env;
    private readonly ApplicationUser _resident;

    public TicketPhotoAttachmentTests()
    {
        _conn.Open();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_conn).Options);
        _db.Database.EnsureCreated();
        Directory.CreateDirectory(_root);
        _env = new FakeWebHostEnvironment { ContentRootPath = _root, WebRootPath = Path.Combine(_root, "wwwroot") };
        _resident = AddUser("resident1");
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private ApplicationUser AddUser(string name)
    {
        var user = new ApplicationUser { UserName = name, Email = name + "@example.test", FullName = name };
        _db.Users.Add(user);
        _db.SaveChanges();
        return user;
    }

    private static ClaimsPrincipal Principal(ApplicationUser user, string role) => new(new ClaimsIdentity(new[]
    {
        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new Claim(ClaimTypes.Name, user.UserName!),
        new Claim(ClaimTypes.Role, role)
    }, "test"));

    private CustomerServiceController Controller()
    {
        var textSvc = new TextModerationService(Options.Create(new TextModerationOptions()));
        var controller = new CustomerServiceController(
            _db,
            TestUserManagers.CreateUserManager(_db),
            null!, // notifications: best-effort and wrapped in try/catch in Create
            null!, // hub: unused by Create
            new FakeLookups(),
            new MemoryCache(new MemoryCacheOptions()),
            new TicketModerationService(textSvc, NullLogger<TicketModerationService>.Instance),
            NullLogger<CustomerServiceController>.Instance);
        var http = new DefaultHttpContext { User = Principal(_resident, "Resident") };
        controller.ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData(),
            ActionDescriptor = new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor() };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    private static CreateTicketViewModel Model() => new()
    {
        Subject = "Cannot log into my account",
        Description = "I'm trying to sign in but it says my password is incorrect. I've verified my email is confirmed. I need to view my canal water level alerts.",
        Category = "Account",
        Priority = "Normal"
    };

    [Fact]
    public async Task TextOnlyTicket_IsCreatedWithoutImage()
    {
        var result = await Controller().Create(Model());

        Assert.IsType<RedirectToActionResult>(result);
        var ticket = await _db.SupportTickets.SingleAsync();
        Assert.Null(ticket.ImagePath);
        Assert.Equal(_resident.Id, ticket.UserId);
        Assert.Equal("Cannot log into my account", ticket.Subject);
    }

    [Fact]
    public async Task LegacyImage_IsServedToOwnerAndStaff_NotToOtherResident()
    {
        await Controller().Create(Model());
        var ticket = await _db.SupportTickets.SingleAsync();
        // Simulate a ticket stored before uploads were removed.
        var folder = Path.Combine(_root, ImagesController.TicketUploadFolder);
        Directory.CreateDirectory(folder);
        await System.IO.File.WriteAllBytesAsync(Path.Combine(folder, "ticket_legacy.png"), new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        ticket.ImagePath = "ticket_legacy.png";
        ticket.ImageExtension = ".png";
        await _db.SaveChangesAsync();
        var other = AddUser("resident2");
        var staff = AddUser("agent1");

        async Task<IActionResult> Get(ClaimsPrincipal user)
        {
            var images = new ImagesController(_db, _env)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
            };
            return await images.GetImage(ticket.SupportTicketId);
        }

        var owner = Assert.IsType<PhysicalFileResult>(await Get(Principal(_resident, "Resident")));
        Assert.Equal("image/png", owner.ContentType);
        Assert.IsType<PhysicalFileResult>(await Get(Principal(staff, "CustomerService")));
        Assert.IsType<NotFoundResult>(await Get(Principal(other, "Resident")));
    }

    [Theory]
    [InlineData("../../appsettings.json")]
    [InlineData("..\\..\\appsettings.json")]
    [InlineData("")]
    [InlineData(null)]
    public void ResolveDiskPath_NeverLeavesStorageFolder(string? imagePath)
    {
        System.IO.File.WriteAllText(Path.Combine(_root, "appsettings.json"), "{}");
        Assert.Null(ImagesController.ResolveDiskPath(_root, _env.WebRootPath, imagePath));
    }
}
