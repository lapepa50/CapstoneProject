using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CapstoneProject.Pages;

[RequestSizeLimit(MaxUploadBytes + RequestOverheadBytes)]
[RequestFormLimits(MultipartBodyLengthLimit = MaxUploadBytes + RequestOverheadBytes)]
[Authorize(Roles = "teacher,parent")]
public sealed class ReportCardsModel : PageModel
{
    private const long MaxUploadBytes = 10 * 1024 * 1024;
    private const int RequestOverheadBytes = 64 * 1024; 
    private static readonly SemaphoreSlim StorageLock = new(1, 1);
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<ReportCardsModel> _logger;

    public ReportCardsModel(IWebHostEnvironment environment, ILogger<ReportCardsModel> logger)
    {
        _environment = environment;
        _logger = logger;
    }

    [BindProperty]
    [Required]
    public string? StudentId { get; set; }

    [BindProperty]
    [Required]
    public string? Term { get; set; }

    [BindProperty]
    [Required]
    public IFormFile? Image { get; set; }

    public IReadOnlyList<StudentOption> Students { get; private set; } = Array.Empty<StudentOption>();
    public IReadOnlyList<string> Terms { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<ReportCard> ReportCards { get; private set; } = Array.Empty<ReportCard>();
    public string? ErrorMessage { get; private set; }
    public string? SuccessMessage { get; private set; }

    private string ReportCardDirectory => Path.Combine(_environment.ContentRootPath, "data", "report-cards");
    private string ImageDirectory => Path.Combine(ReportCardDirectory, "images");
    private string MetadataFile => Path.Combine(ReportCardDirectory, "report-cards.json");

    public async Task OnGetAsync()
    {
        await LoadPageDataAsync();
    }

    public async Task<IActionResult> OnPostUploadAsync()
    {
        if (!User.IsInRole("teacher"))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        await LoadPageDataAsync();
        if (!string.IsNullOrWhiteSpace(ErrorMessage))
        {
            return Page();
        }

        if (!ModelState.IsValid)
        {
            ErrorMessage = "Select a student, term, and report card image before uploading.";
            return Page();
        }

        var student = Students.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, StudentId, StringComparison.OrdinalIgnoreCase));
        if (student is null || !student.Terms.Contains(Term!, StringComparer.OrdinalIgnoreCase))
        {
            ErrorMessage = "Select a valid student and term from the list.";
            return Page();
        }

        if (Image!.Length == 0 || Image.Length > MaxUploadBytes)
        {
            ErrorMessage = "The image must be at most 10 MB and cannot be empty.";
            return Page();
        }

        var extension = Path.GetExtension(Image.FileName).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg") || !await HasValidImageSignatureAsync(Image, extension))
        {
            ErrorMessage = "Upload a valid PNG or JPEG image.";
            return Page();
        }

        await StorageLock.WaitAsync();
        string? savedImagePath = null;
        try
        {
            Directory.CreateDirectory(ImageDirectory);
            var reports = await ReadReportCardsAsync();
            var id = Guid.NewGuid();
            var storedExtension = extension == ".jpeg" ? ".jpg" : extension;
            savedImagePath = Path.Combine(ImageDirectory, $"{id:N}{storedExtension}");

            await using (var destination = new FileStream(savedImagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await Image.CopyToAsync(destination);
            }

            reports.Add(new ReportCard
            {
                Id = id,
                StudentId = student.Id,
                StudentName = student.Name,
                Term = Term!.Trim(),
                UploadedAt = DateTimeOffset.UtcNow,
                Extension = storedExtension
            });
            await WriteReportCardsAsync(reports);
            SuccessMessage = "Report card image uploaded.";
        }
        catch (IOException exception)
        {
            _logger.LogError(exception, "The report card image could not be saved.");
            ErrorMessage = "The report card image could not be saved. Please try again later.";
            DeleteIncompleteImage(savedImagePath);
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogError(exception, "Access to report card storage was denied.");
            ErrorMessage = "The report card image could not be saved. Please try again later.";
            DeleteIncompleteImage(savedImagePath);
        }
        catch (JsonException exception)
        {
            _logger.LogError(exception, "The report card metadata could not be read or written.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
            DeleteIncompleteImage(savedImagePath);
        }
        catch (InvalidDataException exception)
        {
            _logger.LogError(exception, "The report card metadata contains invalid records.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
            DeleteIncompleteImage(savedImagePath);
        }
        finally
        {
            StorageLock.Release();
        }

        await LoadPageDataAsync();
        return Page();
    }

    public async Task<IActionResult> OnGetImageAsync(string id)
    {
        if (!Guid.TryParse(id, out var reportCardId))
        {
            return NotFound();
        }

        try
        {
            var records = await ReadReportCardsAsync();
            var reportCard = records.FirstOrDefault(record => record.Id == reportCardId);
            if (reportCard is null || !IsSupportedExtension(reportCard.Extension))
            {
                return NotFound();
            }

            if (User.IsInRole("parent"))
            {
                var parentId = User.FindFirst("parentId")?.Value;
                if (string.IsNullOrWhiteSpace(parentId))
                {
                    return Forbid();
                }

                var students = await ReadStudentsAsync();
                if (!students.Any(student =>
                        string.Equals(student.Id, reportCard.StudentId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(student.ParentId, parentId, StringComparison.OrdinalIgnoreCase)))
                {
                    return NotFound();
                }
            }

            var imagePath = Path.Combine(ImageDirectory, $"{reportCard.Id:N}{reportCard.Extension}");
            if (!System.IO.File.Exists(imagePath))
            {
                return NotFound();
            }

            var contentType = reportCard.Extension == ".png" ? "image/png" : "image/jpeg";
            return PhysicalFile(imagePath, contentType);
        }
        catch (IOException exception)
        {
            _logger.LogError(exception, "The report card image {ReportCardId} could not be read.", reportCardId);
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogError(exception, "Access to report card storage was denied.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
        catch (JsonException exception)
        {
            _logger.LogError(exception, "The report card metadata could not be read.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
        catch (InvalidDataException exception)
        {
            _logger.LogError(exception, "The report card metadata contains invalid records.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    private async Task LoadPageDataAsync()
    {
        try
        {
            var students = await ReadStudentsAsync();
            if (User.IsInRole("parent"))
            {
                var parentId = User.FindFirst("parentId")?.Value;
                if (string.IsNullOrWhiteSpace(parentId))
                {
                    ErrorMessage = "Your account is not linked to a student. Please contact an administrator.";
                    return;
                }

                students = students
                    .Where(student => string.Equals(student.ParentId, parentId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            Students = students;
            Terms = Students.SelectMany(student => student.Terms)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(term => term, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var studentIds = Students.Select(student => student.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            ReportCards = (await ReadReportCardsAsync())
                .Where(report => studentIds.Contains(report.StudentId))
                .OrderByDescending(report => report.UploadedAt)
                .ToList();
        }
        catch (FileNotFoundException exception)
        {
            _logger.LogError(exception, "The student grades file was not found.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
        catch (IOException exception)
        {
            _logger.LogError(exception, "Report card data could not be read.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogError(exception, "Access to report card data was denied.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
        catch (JsonException exception)
        {
            _logger.LogError(exception, "Report card or grade data contains invalid JSON.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
        catch (InvalidDataException exception)
        {
            _logger.LogError(exception, "Report card or grade data contains invalid records.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
    }

    private async Task<IReadOnlyList<StudentOption>> ReadStudentsAsync()
    {
        var gradesPath = Path.Combine(_environment.ContentRootPath, "data", "student-grades.json");
        var json = await System.IO.File.ReadAllTextAsync(gradesPath);
        var gradeFile = JsonSerializer.Deserialize<GradeFile>(json, JsonOptions);
        if (gradeFile?.Records is null || gradeFile.Records.Any(record =>
                record is null || string.IsNullOrWhiteSpace(record.StudentId) ||
                string.IsNullOrWhiteSpace(record.StudentName) || string.IsNullOrWhiteSpace(record.ParentId) ||
                string.IsNullOrWhiteSpace(record.Term)))
        {
            throw new InvalidDataException("The student grades file does not contain valid student records.");
        }

        return gradeFile.Records
            .Cast<GradeRecord>()
            .GroupBy(record => record.StudentId!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new StudentOption(
                group.Key,
                group.First().StudentName!,
                group.First().ParentId!,
                group.Select(record => record.Term!).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
            .OrderBy(student => student.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<List<ReportCard>> ReadReportCardsAsync()
    {
        if (!System.IO.File.Exists(MetadataFile))
        {
            return new List<ReportCard>();
        }

        var json = await System.IO.File.ReadAllTextAsync(MetadataFile);
        var metadata = JsonSerializer.Deserialize<ReportCardFile>(json, JsonOptions);
        if (metadata?.Records is null || metadata.Records.Any(record =>
                record is null || record.Id == Guid.Empty || string.IsNullOrWhiteSpace(record.StudentId) ||
                string.IsNullOrWhiteSpace(record.StudentName) || string.IsNullOrWhiteSpace(record.Term) ||
                !IsSupportedExtension(record.Extension)))
        {
            throw new InvalidDataException("The report card metadata file contains invalid records.");
        }

        return metadata.Records.Cast<ReportCard>().ToList();
    }

    private async Task WriteReportCardsAsync(List<ReportCard> records)
    {
        var temporaryFile = Path.Combine(ReportCardDirectory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            var json = JsonSerializer.Serialize(new ReportCardFile { Records = records }, new JsonSerializerOptions { WriteIndented = true });
            await System.IO.File.WriteAllTextAsync(temporaryFile, json);
            System.IO.File.Move(temporaryFile, MetadataFile, overwrite: true);
        }
        finally
        {
            if (System.IO.File.Exists(temporaryFile))
            {
                System.IO.File.Delete(temporaryFile);
            }
        }
    }

    private static async Task<bool> HasValidImageSignatureAsync(IFormFile image, string extension)
    {
        var expectedHeader = extension == ".png"
            ? new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }
            : new byte[] { 0xFF, 0xD8, 0xFF };
        if (image.Length < expectedHeader.Length)
        {
            return false;
        }

        await using var stream = image.OpenReadStream();
        var header = new byte[expectedHeader.Length];
        var bytesRead = await stream.ReadAsync(header);
        return bytesRead == expectedHeader.Length && header.SequenceEqual(expectedHeader);
    }

    private void DeleteIncompleteImage(string? imagePath)
    {
        if (imagePath is null || !System.IO.File.Exists(imagePath))
        {
            return;
        }

        try
        {
            System.IO.File.Delete(imagePath);
        }
        catch (IOException exception)
        {
            _logger.LogWarning(exception, "An incomplete report card image could not be removed at {ImagePath}.", imagePath);
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogWarning(exception, "Access was denied while removing an incomplete report card image at {ImagePath}.", imagePath);
        }
    }

    private static bool IsSupportedExtension(string? extension) => extension is ".png" or ".jpg";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed class GradeFile
    {
        public GradeFile()
        {
        }

        public List<GradeRecord?>? Records { get; set; }
    }

    private sealed class GradeRecord
    {
        public GradeRecord()
        {
        }

        public string? StudentId { get; set; }
        public string? StudentName { get; set; }
        public string? ParentId { get; set; }
        public string? Term { get; set; }
    }

    private sealed class ReportCardFile
    {
        public ReportCardFile()
        {
        }

        public List<ReportCard?>? Records { get; set; }
    }

    public sealed class ReportCard
    {
        public Guid Id { get; set; }
        public string StudentId { get; set; } = string.Empty;
        public string StudentName { get; set; } = string.Empty;
        public string Term { get; set; } = string.Empty;
        public DateTimeOffset UploadedAt { get; set; }
        public string Extension { get; set; } = string.Empty;
    }

    public sealed record StudentOption(string Id, string Name, string ParentId, IReadOnlyList<string> Terms);
}
