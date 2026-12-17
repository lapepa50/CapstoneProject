using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CapstoneProject.Pages
{
    public class LoginModel : PageModel
    {
        private const int PasswordIterations = 600_000;
        private const int SaltSize = 16;
        private const int HashSize = 32;
        private readonly IWebHostEnvironment _environment;
        private readonly ILogger<LoginModel> _logger;

        public LoginModel(IWebHostEnvironment environment, ILogger<LoginModel> logger)
        {
            _environment = environment;
            _logger = logger;
        }

        [BindProperty]
        [Required]
        public string? Username { get; set; }

        [BindProperty]
        [Required]
        public string? Password { get; set; }

        public string? ErrorMessage { get; private set; }
        public string? SuccessMessage { get; private set; }

        public void OnGet()
        {
        }

        public async Task<IActionResult> OnPostAsync()
        {
            if (!ModelState.IsValid)
            {
                return Page();
            }

            var usersFile = Path.Combine(_environment.ContentRootPath, "data", "users.json");

            try
            {
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var usersData = JsonSerializer.Deserialize<UserFile>(System.IO.File.ReadAllText(usersFile), jsonOptions);
                if (usersData?.Users is null || usersData.Users.Any(user =>
                        user is null || string.IsNullOrWhiteSpace(user.Username) ||
                        string.IsNullOrWhiteSpace(user.Salt) || string.IsNullOrWhiteSpace(user.PasswordHash) ||
                        string.IsNullOrWhiteSpace(user.Role) ||
                        (string.Equals(user.Role, "parent", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(user.ParentId)) ||
                        (string.Equals(user.Role, "teacher", StringComparison.OrdinalIgnoreCase) &&
                            (string.IsNullOrWhiteSpace(user.EmployeeId) || string.IsNullOrWhiteSpace(user.TeacherId)))))
                {
                    throw new InvalidDataException("The users file does not contain valid user records.");
                }

                var user = usersData.Users.FirstOrDefault(candidate =>
                    string.Equals(candidate!.Username, Username!.Trim(), StringComparison.OrdinalIgnoreCase));

                if (user is null || !VerifyPassword(Password!, user))
                {
                    ErrorMessage = "Invalid username or password.";
                    return Page();
                }

                var claims = new List<Claim>
                {
                    new(ClaimTypes.Name, user.Username!),
                    new(ClaimTypes.Role, user.Role!)
                };
                if (string.Equals(user.Role, "parent", StringComparison.OrdinalIgnoreCase))
                {
                    claims.Add(new Claim("parentId", user.ParentId!));
                }
                else if (string.Equals(user.Role, "teacher", StringComparison.OrdinalIgnoreCase))
                {
                    claims.Add(new Claim("employeeId", user.EmployeeId!));
                    claims.Add(new Claim("teacherId", user.TeacherId!));
                }

                var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
                await HttpContext.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    new ClaimsPrincipal(identity));

                return RedirectToAction("Dashboard", "UserPage");
            }
            catch (FileNotFoundException exception)
            {
                _logger.LogError(exception, "The user data file was not found at {UsersFile}.", usersFile);
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
            catch (IOException exception)
            {
                _logger.LogError(exception, "The user data file could not be read at {UsersFile}.", usersFile);
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
            catch (JsonException exception)
            {
                _logger.LogError(exception, "The user data file contains invalid JSON at {UsersFile}.", usersFile);
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
            catch (InvalidDataException exception)
            {
                _logger.LogError(exception, "The user data file contains invalid user records at {UsersFile}.", usersFile);
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
            catch (FormatException exception)
            {
                _logger.LogError(exception, "The user data file contains an invalid password hash encoding.");
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
        }

        private static bool VerifyPassword(string password, UserRecord user)
        {
            var salt = Convert.FromBase64String(user.Salt!);
            var expectedHash = Convert.FromBase64String(user.PasswordHash!);
            if (salt.Length != SaltSize || expectedHash.Length != HashSize)
            {
                throw new InvalidDataException("The user data file contains an invalid password hash.");
            }

            var actualHash = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                PasswordIterations,
                HashAlgorithmName.SHA256,
                HashSize);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }

        private sealed class UserFile
        {
            public List<UserRecord?>? Users { get; set; }
        }

        private sealed class UserRecord
        {
            public string? Username { get; set; }
            public string? Salt { get; set; }
            public string? PasswordHash { get; set; }
            public string? Role { get; set; }
            public string? ParentId { get; set; }
            public string? EmployeeId { get; set; }
            public string? TeacherId { get; set; }
        }
    }
}
