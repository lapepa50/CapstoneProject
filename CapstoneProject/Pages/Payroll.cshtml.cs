using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CapstoneProject.Pages;

[Authorize(Roles = "admin,teacher")]
public sealed class PayrollModel : PageModel
{
    private readonly IWebHostEnvironment _environment; // reference to the web hosting environment to access the content root path for locating the payroll JSON file
    private readonly ILogger<PayrollModel> _logger; // reference to the logger for logging errors and information related to payroll processing

    public PayrollModel(IWebHostEnvironment environment, ILogger<PayrollModel> logger) // constructor that initializes the PayrollModel with the web hosting environment and logger
    {
        _environment = environment;
        _logger = logger;
    }

    public PayrollPeriod? Period { get; private set; } // property to hold the payroll period information, which includes start date, end date, and currency
    public IReadOnlyList<PayrollRecord> Records { get; private set; } = Array.Empty<PayrollRecord>(); // property to hold the list of payroll records, which includes employee ID, teacher name, hours worked, net pay, payment date, and status
    public bool IsAdministrator => User.IsInRole("admin"); // property to determine if the current user has the "admin" role, which allows them to view all payroll records; if false, the user can only view their own payroll record based on their employee ID
    public string? ErrorMessage { get; private set; } // property to hold any error messages that may occur during payroll processing, such as file not found, invalid JSON, or invalid payroll records; this message can be displayed on the page to inform the user of any issues

    public async Task OnGetAsync() // method that handles the GET request for the Payroll page; it reads the payroll JSON file, deserializes it into a PayrollFile object, validates the data, and populates the Period and Records properties for display on the page
    {
        var payrollFile = Path.Combine(_environment.ContentRootPath, "data", "teacher-payroll.json"); // construct the full path to the payroll JSON file located in the "data" folder of the content root path

        try // attempt to read and process the payroll JSON file
        {
            var json = await System.IO.File.ReadAllTextAsync(payrollFile);
            var payrollData = JsonSerializer.Deserialize<PayrollFile>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (payrollData?.Period is null || string.IsNullOrWhiteSpace(payrollData.Period.StartDate) || // validate that the payroll period information is present and contains valid start and end dates
                string.IsNullOrWhiteSpace(payrollData.Period.EndDate) || payrollData.Records is null || // validate that the payroll records list is present and contains valid records
                payrollData.Records.Any(record => // validate that each payroll record contains valid data, including non-null employee ID, teacher name, payment date, status, and non-negative hours and net pay
                    record is null || string.IsNullOrWhiteSpace(record.EmployeeId) ||
                    string.IsNullOrWhiteSpace(record.TeacherName) || string.IsNullOrWhiteSpace(record.PaymentDate) ||
                    string.IsNullOrWhiteSpace(record.Status) || record.Hours < 0 || record.NetPay < 0))
            {
                throw new InvalidDataException("The teacher payroll file does not contain valid payroll records.");
            }

            Period = payrollData.Period; // assign the payroll period information to the Period property for display on the page
            var records = payrollData.Records.Cast<PayrollRecord>(); // cast the list of payroll records to a strongly-typed IEnumerable<PayrollRecord> for further processing
            if (!IsAdministrator) // if the current user is not an administrator, filter the payroll records to only include the record that matches the user's employee ID; this ensures that teachers can only view their own payroll information
            {
                var employeeId = User.FindFirst("employeeId")?.Value; // retrieve the employee ID claim from the authenticated user's claims; this claim is used to identify the teacher's payroll record
                if (string.IsNullOrWhiteSpace(employeeId))
                {
                    ErrorMessage = "Your account is not linked to a payroll record. Please contact an administrator.";
                    return;
                }

                records = records.Where(record => // filter the payroll records to only include the record that matches the user's employee ID, ignoring case differences
                    string.Equals(record.EmployeeId, employeeId, StringComparison.OrdinalIgnoreCase));
            }

            Records = records.OrderBy(record => record.TeacherName, StringComparer.OrdinalIgnoreCase).ToList(); // sort the filtered payroll records by teacher name in ascending order, ignoring case differences, and assign the sorted list to the Records property for display on the page
        }
        catch (FileNotFoundException exception) // if the payroll JSON file is not found, log the error and set an error message to display on the page
        {
            _logger.LogError(exception, "The teacher payroll file was not found at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
        catch (IOException exception) // if there is an error while reading the payroll JSON file, log the error and set an error message to display on the page
        {
            _logger.LogError(exception, "The teacher payroll file could not be read at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
        catch (UnauthorizedAccessException exception) // if access to the payroll JSON file is denied, log the error and set an error message to display on the page
        {
            _logger.LogError(exception, "Access to the teacher payroll file was denied at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
        catch (JsonException exception) // if there is an error while parsing the JSON in the payroll file, log the error and set an error message to display on the page
        {
            _logger.LogError(exception, "The teacher payroll file contains invalid JSON at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
        catch (InvalidDataException exception) // if the payroll JSON file contains invalid payroll records, log the error and set an error message to display on the page
        {
            _logger.LogError(exception, "The teacher payroll file contains invalid records at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
    }

    private sealed class PayrollFile // class that represents the structure of the JSON file that stores the payroll data; it contains properties for the payroll period and a list of payroll records
    {
        [JsonPropertyName("payrollPeriod")]
        public PayrollPeriod? Period { get; set; }
        public List<PayrollRecord?>? Records { get; set; }
    }

    public sealed class PayrollPeriod // class that represents the payroll period information, which includes the start date, end date, and currency; this information is used to display the payroll period on the page
    {
        public string StartDate { get; set; } = string.Empty;
        public string EndDate { get; set; } = string.Empty;
        public string Currency { get; set; } = "USD";
    }

    public sealed class PayrollRecord // class that represents a single payroll record, which includes the employee ID, teacher name, hours worked, net pay, payment date, and status; this information is used to display the payroll records on the page
    {
        public string EmployeeId { get; set; } = string.Empty;
        public string TeacherName { get; set; } = string.Empty;
        public decimal Hours { get; set; }
        public decimal NetPay { get; set; }
        public string PaymentDate { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
    }
}
