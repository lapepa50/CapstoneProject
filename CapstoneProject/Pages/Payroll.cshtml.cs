using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CapstoneProject.Pages;

[Authorize(Roles = "admin,teacher")]
public sealed class PayrollModel : PageModel
{
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<PayrollModel> _logger;

    public PayrollModel(IWebHostEnvironment environment, ILogger<PayrollModel> logger)
    {
        _environment = environment;
        _logger = logger;
    }

    public PayrollPeriod? Period { get; private set; }
    public IReadOnlyList<PayrollRecord> Records { get; private set; } = Array.Empty<PayrollRecord>();
    public bool IsAdministrator => User.IsInRole("admin");
    public string? ErrorMessage { get; private set; }

    public async Task OnGetAsync()
    {
        var payrollFile = Path.Combine(_environment.ContentRootPath, "data", "teacher-payroll.json");

        try
        {
            var json = await System.IO.File.ReadAllTextAsync(payrollFile);
            var payrollData = JsonSerializer.Deserialize<PayrollFile>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (payrollData?.Period is null || string.IsNullOrWhiteSpace(payrollData.Period.StartDate) ||
                string.IsNullOrWhiteSpace(payrollData.Period.EndDate) || payrollData.Records is null ||
                payrollData.Records.Any(record =>
                    record is null || string.IsNullOrWhiteSpace(record.EmployeeId) ||
                    string.IsNullOrWhiteSpace(record.TeacherName) || string.IsNullOrWhiteSpace(record.PaymentDate) ||
                    string.IsNullOrWhiteSpace(record.Status) || record.Hours < 0 || record.NetPay < 0))
            {
                throw new InvalidDataException("The teacher payroll file does not contain valid payroll records.");
            }

            Period = payrollData.Period;
            var records = payrollData.Records.Cast<PayrollRecord>();
            if (!IsAdministrator)
            {
                var employeeId = User.FindFirst("employeeId")?.Value;
                if (string.IsNullOrWhiteSpace(employeeId))
                {
                    ErrorMessage = "Your account is not linked to a payroll record. Please contact an administrator.";
                    return;
                }

                records = records.Where(record =>
                    string.Equals(record.EmployeeId, employeeId, StringComparison.OrdinalIgnoreCase));
            }

            Records = records.OrderBy(record => record.TeacherName, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (FileNotFoundException exception)
        {
            _logger.LogError(exception, "The teacher payroll file was not found at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
        catch (IOException exception)
        {
            _logger.LogError(exception, "The teacher payroll file could not be read at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogError(exception, "Access to the teacher payroll file was denied at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
        catch (JsonException exception)
        {
            _logger.LogError(exception, "The teacher payroll file contains invalid JSON at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
        catch (InvalidDataException exception)
        {
            _logger.LogError(exception, "The teacher payroll file contains invalid records at {PayrollFile}.", payrollFile);
            ErrorMessage = "Payroll is temporarily unavailable. Please try again later.";
        }
    }

    private sealed class PayrollFile
    {
        [JsonPropertyName("payrollPeriod")]
        public PayrollPeriod? Period { get; set; }
        public List<PayrollRecord?>? Records { get; set; }
    }

    public sealed class PayrollPeriod
    {
        public string StartDate { get; set; } = string.Empty;
        public string EndDate { get; set; } = string.Empty;
        public string Currency { get; set; } = "USD";
    }

    public sealed class PayrollRecord
    {
        public string EmployeeId { get; set; } = string.Empty;
        public string TeacherName { get; set; } = string.Empty;
        public decimal Hours { get; set; }
        public decimal NetPay { get; set; }
        public string PaymentDate { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
    }
}
