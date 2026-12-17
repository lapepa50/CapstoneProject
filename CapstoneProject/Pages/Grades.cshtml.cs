using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CapstoneProject.Pages
{
    [Authorize(Roles = "teacher,parent")]
    public class gradesModel : PageModel
    {
        private static readonly SemaphoreSlim GradeFileLock = new(1, 1);
        private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
        private static readonly JsonSerializerOptions WriteOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        private readonly IWebHostEnvironment _environment;
        private readonly ILogger<gradesModel> _logger;

        public gradesModel(IWebHostEnvironment environment, ILogger<gradesModel> logger)
        {
            _environment = environment;
            _logger = logger;
        }

        [BindProperty]
        public string? StudentId { get; set; }

        [BindProperty]
        public string? CourseName { get; set; }

        [BindProperty]
        public string? Term { get; set; }

        [BindProperty]
        public string? Grade { get; set; }

        [BindProperty]
        public decimal Percentage { get; set; }

        public IReadOnlyList<StudentGrade> Grades { get; private set; } = Array.Empty<StudentGrade>();
        public string? ErrorMessage { get; private set; }
        public string? SuccessMessage { get; private set; }
        public bool CanEdit => User.IsInRole("teacher");

        public async Task OnGetAsync()
        {
            await LoadGradesAsync();
        }

        public async Task<IActionResult> OnPostUpdateAsync()
        {
            if (!CanEdit)
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            var teacherId = User.FindFirst("teacherId")?.Value;
            if (string.IsNullOrWhiteSpace(teacherId))
            {
                ErrorMessage = "Your account is not linked to a teacher ID. Please contact an administrator.";
                await LoadGradesAsync();
                return Page();
            }

            if (string.IsNullOrWhiteSpace(StudentId) || string.IsNullOrWhiteSpace(CourseName) ||
                string.IsNullOrWhiteSpace(Term) || string.IsNullOrWhiteSpace(Grade) ||
                Grade.Trim().Length > 20 || Grade.Any(char.IsControl) || Percentage is < 0 or > 100)
            {
                ErrorMessage = "Enter a valid grade and a percentage from 0 to 100.";
                await LoadGradesAsync();
                return Page();
            }

            var gradesFile = Path.Combine(_environment.ContentRootPath, "data", "student-grades.json");
            await GradeFileLock.WaitAsync();
            try
            {
                var gradeData = await ReadGradeFileAsync(gradesFile);
                var record = gradeData.Records!.FirstOrDefault(candidate =>
                    string.Equals(candidate!.StudentId, StudentId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.CourseName, CourseName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.Term, Term, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.TeacherId, teacherId, StringComparison.OrdinalIgnoreCase));

                if (record is null)
                {
                    return NotFound();
                }

                record.Grade = Grade.Trim();
                record.Percentage = Percentage;
                record.LastUpdated = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
                await WriteGradeFileAsync(gradesFile, gradeData);
                SuccessMessage = "Grade updated successfully.";
            }
            catch (FileNotFoundException exception)
            {
                _logger.LogError(exception, "The student grades file was not found at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (IOException exception)
            {
                _logger.LogError(exception, "The student grades file could not be updated at {GradesFile}.", gradesFile);
                ErrorMessage = "The grade could not be saved. Please try again later.";
            }
            catch (UnauthorizedAccessException exception)
            {
                _logger.LogError(exception, "Access to the student grades file was denied at {GradesFile}.", gradesFile);
                ErrorMessage = "The grade could not be saved. Please try again later.";
            }
            catch (JsonException exception)
            {
                _logger.LogError(exception, "The student grades file contains invalid JSON at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (InvalidDataException exception)
            {
                _logger.LogError(exception, "The student grades file contains invalid grade records at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            finally
            {
                GradeFileLock.Release();
            }

            await LoadGradesAsync();
            return Page();
        }

        private async Task LoadGradesAsync()
        {
            var gradesFile = Path.Combine(_environment.ContentRootPath, "data", "student-grades.json");

            try
            {
                var gradeData = await ReadGradeFileAsync(gradesFile);
                var grades = gradeData.Records!.Cast<StudentGrade>().ToList();
                if (User.IsInRole("parent"))
                {
                    var parentId = User.FindFirst("parentId")?.Value;
                    if (string.IsNullOrWhiteSpace(parentId))
                    {
                        ErrorMessage = "Your account is not linked to a parent ID. Please contact an administrator.";
                        return;
                    }

                    grades = grades
                        .Where(grade => string.Equals(grade.ParentId, parentId, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
                else if (User.IsInRole("teacher"))
                {
                    var teacherId = User.FindFirst("teacherId")?.Value;
                    if (string.IsNullOrWhiteSpace(teacherId))
                    {
                        ErrorMessage = "Your account is not linked to a teacher ID. Please contact an administrator.";
                        return;
                    }

                    grades = grades
                        .Where(grade => string.Equals(grade.TeacherId, teacherId, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                Grades = grades;
            }
            catch (FileNotFoundException exception)
            {
                _logger.LogError(exception, "The student grades file was not found at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (IOException exception)
            {
                _logger.LogError(exception, "The student grades file could not be read at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (UnauthorizedAccessException exception)
            {
                _logger.LogError(exception, "Access to the student grades file was denied at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (JsonException exception)
            {
                _logger.LogError(exception, "The student grades file contains invalid JSON at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (InvalidDataException exception)
            {
                _logger.LogError(exception, "The student grades file contains invalid grade records at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
        }

        private static async Task<GradeFile> ReadGradeFileAsync(string gradesFile)
        {
            var json = await System.IO.File.ReadAllTextAsync(gradesFile);
            var gradeData = JsonSerializer.Deserialize<GradeFile>(json, ReadOptions);
            if (gradeData?.Records is null || gradeData.Records.Any(grade =>
                    grade is null || string.IsNullOrWhiteSpace(grade.StudentId) ||
                    string.IsNullOrWhiteSpace(grade.StudentName) || string.IsNullOrWhiteSpace(grade.ParentId) ||
                    string.IsNullOrWhiteSpace(grade.TeacherId) || string.IsNullOrWhiteSpace(grade.CourseName) ||
                    string.IsNullOrWhiteSpace(grade.Term) || string.IsNullOrWhiteSpace(grade.Grade) ||
                    grade.Percentage is < 0 or > 100))
            {
                throw new InvalidDataException("The student grades file does not contain valid grade records.");
            }

            return gradeData;
        }

        private static async Task WriteGradeFileAsync(string gradesFile, GradeFile gradeData)
        {
            var temporaryFile = Path.Combine(Path.GetDirectoryName(gradesFile)!, $"{Guid.NewGuid():N}.tmp");
            try
            {
                var json = JsonSerializer.Serialize(gradeData, WriteOptions);
                await System.IO.File.WriteAllTextAsync(temporaryFile, json);
                System.IO.File.Move(temporaryFile, gradesFile, overwrite: true);
            }
            finally
            {
                if (System.IO.File.Exists(temporaryFile))
                {
                    System.IO.File.Delete(temporaryFile);
                }
            }
        }

        private sealed class GradeFile
        {
            public GradeFile()
            {
            }

            public string? AcademicYear { get; set; }
            public string? Term { get; set; }
            public List<StudentGrade?>? Records { get; set; }
        }

        public sealed class StudentGrade
        {
            public string? StudentId { get; set; }
            public string? StudentName { get; set; }
            public string? ParentId { get; set; }
            public string? TeacherId { get; set; }
            public string? CourseName { get; set; }
            public string? Term { get; set; }
            public string? Grade { get; set; }
            public decimal Percentage { get; set; }
            public string? LastUpdated { get; set; }
        }
    }
}
