using System.Security.Claims;

namespace COMS_MVC.Controllers
{
    [Authorize]
    [Route("Images")]
    public class ImagesController : Controller
    {
        /// <summary>Private ticket photo storage under the content root (never served statically).</summary>
        public const string TicketUploadFolder = "App_Data/ticket-uploads";

        private readonly ApplicationDbContext _context;
        private readonly IWebHostEnvironment _env;

        public ImagesController(ApplicationDbContext context, IWebHostEnvironment env)
        {
            _context = context;
            _env = env;
        }

        /// <summary>
        /// Serves an uploaded ticket image with ownership authorization.
        /// Only the ticket owner, CustomerService role, or Admin can access.
        /// </summary>
        [HttpGet("{ticketId:int}")]
        public async Task<IActionResult> GetImage(int ticketId)
        {
            var ticket = await _context.SupportTickets.AsNoTracking()
                .FirstOrDefaultAsync(t => t.SupportTicketId == ticketId);
            if (ticket == null)
            {
                return NotFound();
            }

            var isOwner = int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
                && ticket.UserId == userId;
            var isStaff = User.IsInRole("CustomerService") || User.IsInRole("Admin");
            if (!isOwner && !isStaff)
            {
                // 404, not 403: do not reveal that another user's ticket exists.
                return NotFound();
            }

            var fullPath = ResolveDiskPath(_env.ContentRootPath, _env.WebRootPath, ticket.ImagePath);
            if (fullPath == null)
            {
                return NotFound();
            }

            Response.Headers.CacheControl = "private, max-age=3600";
            return PhysicalFile(fullPath, GetContentType(ticket.ImageExtension));
        }

        /// <summary>
        /// Maps a stored ImagePath to an existing file, or null. Only the file
        /// name is used (no directory parts), and the result must stay inside the
        /// storage folder. Checks the private folder first, then the legacy
        /// wwwroot/uploads/tickets folder used by older tickets.
        /// </summary>
        public static string? ResolveDiskPath(string? contentRoot, string? webRoot, string? imagePath)
        {
            var fileName = Path.GetFileName(imagePath ?? string.Empty);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            var folders = new[]
            {
                string.IsNullOrEmpty(contentRoot) ? null : Path.Combine(contentRoot, TicketUploadFolder),
                string.IsNullOrEmpty(webRoot) ? null : Path.Combine(webRoot, "uploads", "tickets"),
            };
            foreach (var folder in folders)
            {
                if (folder == null) continue;
                var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(Path.Combine(root, fileName));
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(full))
                {
                    return full;
                }
            }
            return null;
        }

        private static string GetContentType(string? extension) =>
            (extension ?? string.Empty).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                _ => "application/octet-stream"
            };
    }
}
