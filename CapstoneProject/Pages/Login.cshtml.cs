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
        private const int PasswordIterations = 600_000; // number of iterations for the PBKDF2 password hashing algorithm
        private const int SaltSize = 16; // size of the salt in bytes for the PBKDF2 password hashing algorithm
        private const int HashSize = 32; // size of the hash in bytes for the PBKDF2 password hashing algorithm
        private readonly IWebHostEnvironment _environment; // reference to the web host environment to access the content root path for reading the users.json file
        private readonly ILogger<LoginModel> _logger; // reference to the logger for logging errors and information during the login process

        public LoginModel(IWebHostEnvironment environment, ILogger<LoginModel> logger) // constructor that initializes the web host environment and logger references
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
            if (!ModelState.IsValid) // if the model state is not valid (i.e., the username or password is missing), return the page with validation errors
            {
                return Page();
            }

            var usersFile = Path.Combine(_environment.ContentRootPath, "data", "users.json"); // path to the users.json file that contains the user records for authentication

            try // try to read the users.json file and validate the user credentials; if any error occurs, log the error and set an error message to display on the page
            {
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true }; // configure the JSON serializer options to ignore case when deserializing the user records from the users.json file
                var usersData = JsonSerializer.Deserialize<UserFile>(System.IO.File.ReadAllText(usersFile), jsonOptions); // deserialize the users.json file into a UserFile object that contains a list of user records
                if (usersData?.Users is null || usersData.Users.Any(user => // validate that each user record contains all required fields; if any user record is missing a required field, throw an InvalidDataException
                        user is null || string.IsNullOrWhiteSpace(user.Username) || // check if the user record is null or if the username is null or whitespace
                        string.IsNullOrWhiteSpace(user.Salt) || string.IsNullOrWhiteSpace(user.PasswordHash) || // check if the salt or password hash is null or whitespace
                        string.IsNullOrWhiteSpace(user.Role) ||
                        (string.Equals(user.Role, "parent", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(user.ParentId)) ||// check if the role is "parent" and if the parent ID is null or whitespace
                        (string.Equals(user.Role, "teacher", StringComparison.OrdinalIgnoreCase) && // check if the role is "teacher" and if the employee ID or teacher ID is null or whitespace
                            (string.IsNullOrWhiteSpace(user.EmployeeId) || string.IsNullOrWhiteSpace(user.TeacherId))))) // check if the role is "teacher" and if the employee ID or teacher ID is null or whitespace
                {
                    throw new InvalidDataException("The users file does not contain valid user records.");
                }

                var user = usersData.Users.FirstOrDefault(candidate => // find the user record that matches the provided username (case-insensitive)
                    string.Equals(candidate!.Username, Username!.Trim(), StringComparison.OrdinalIgnoreCase));

                if (user is null || !VerifyPassword(Password!, user)) // if the user record is not found or the password does not match, set an error message and return the page
                {
                    ErrorMessage = "Invalid username or password.";
                    return Page();
                }

                var claims = new List<Claim> // create a list of claims for the authenticated user, including their username and role
                {
                    new(ClaimTypes.Name, user.Username!),
                    new(ClaimTypes.Role, user.Role!)
                };
                if (string.Equals(user.Role, "parent", StringComparison.OrdinalIgnoreCase)) // if the user is a parent, add a claim for their parent ID
                {
                    claims.Add(new Claim("parentId", user.ParentId!));
                }
                else if (string.Equals(user.Role, "teacher", StringComparison.OrdinalIgnoreCase)) // if the user is a teacher, add claims for their employee ID and teacher ID
                {
                    claims.Add(new Claim("employeeId", user.EmployeeId!));
                    claims.Add(new Claim("teacherId", user.TeacherId!));
                }

                var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme); // create a claims identity for the authenticated user using the cookie authentication scheme
                await HttpContext.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    new ClaimsPrincipal(identity));

                return RedirectToAction("Dashboard", "UserPage");
            }
            catch (FileNotFoundException exception) // if the users.json file is not found, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The user data file was not found at {UsersFile}.", usersFile);
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
            catch (IOException exception) // if there is an error while reading the users.json file, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The user data file could not be read at {UsersFile}.", usersFile);
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
            catch (JsonException exception) // if there is an error while parsing the JSON in the users.json file, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The user data file could not be read at {UsersFile}.", usersFile);
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
            catch (InvalidDataException exception) // if the users.json file contains invalid user records, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The user data file contains invalid user records at {UsersFile}.", usersFile);
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
            catch (FormatException exception) // if the salt or password hash in the user record is not a valid Base64 string, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The user data file contains an invalid password hash encoding.");
                ErrorMessage = "Login is temporarily unavailable. Please try again later.";
                return Page();
            }
        }

        private static bool VerifyPassword(string password, UserRecord user) // method to verify the provided password against the stored password hash and salt for the user record; returns true if the password is valid, false otherwise
        {
            var salt = Convert.FromBase64String(user.Salt!); // convert the Base64-encoded salt from the user record to a byte array
            var expectedHash = Convert.FromBase64String(user.PasswordHash!); // convert the Base64-encoded password hash from the user record to a byte array
            if (salt.Length != SaltSize || expectedHash.Length != HashSize) // if the salt or password hash is not the expected size, throw an InvalidDataException to indicate that the user data file contains an invalid password hash
            {
                throw new InvalidDataException("The user data file contains an invalid password hash.");
            }

            var actualHash = Rfc2898DeriveBytes.Pbkdf2( // derive the hash of the provided password using the stored salt, number of iterations, hash algorithm, and expected hash size
                password,
                salt,
                PasswordIterations,
                HashAlgorithmName.SHA256,
                HashSize);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash); // compare the derived hash with the expected hash in a fixed-time manner to prevent timing attacks; return true if they match, false otherwise
        }

        private sealed class UserFile // class that represents the structure of the JSON file that stores the user records; it contains a property for a list of user records
        {
            public List<UserRecord?>? Users { get; set; }
        }

        private sealed class UserRecord // class that represents a single user record in the JSON file; it contains properties for the username, salt, password hash, role, parent ID, employee ID, and teacher ID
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
