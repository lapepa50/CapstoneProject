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
        private static readonly SemaphoreSlim GradeFileLock = new(1, 1); // semaphore to ensure that only one thread can read/write the grades file at a time
        private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true }; // options for reading JSON with case-insensitive property names
        private static readonly JsonSerializerOptions WriteOptions = new() // options for writing JSON with camelCase property names and indented formatting
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // use camelCase for property names in the JSON output
            WriteIndented = true
        };
        private readonly IWebHostEnvironment _environment; // reference to the web host environment to access the content root path
        private readonly ILogger<gradesModel> _logger; // reference to the logger for logging errors and information

        public gradesModel(IWebHostEnvironment environment, ILogger<gradesModel> logger) // constructor that initializes the environment and logger fields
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

        public IReadOnlyList<StudentGrade> Grades { get; private set; } = Array.Empty<StudentGrade>(); // list of student grades to be displayed on the page
        public string? ErrorMessage { get; private set; } // error message to be displayed on the page if there is an issue with loading or updating grades
        public string? SuccessMessage { get; private set; } // success message to be displayed on the page if a grade is updated successfully
        public bool CanEdit => User.IsInRole("teacher"); // property that indicates whether the current user has permission to edit grades (only teachers can edit)

        public async Task OnGetAsync()
        {
            await LoadGradesAsync(); // load the grades from the JSON file when the page is accessed via a GET request
        }

        public async Task<IActionResult> OnPostUpdateAsync()
        {
            if (!CanEdit) // check if the user has permission to edit grades; if not, return a 403 Forbidden status code
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            var teacherId = User.FindFirst("teacherId")?.Value; // get the teacher ID from the user's claims to ensure that the user is authorized to update grades for their own students
            if (string.IsNullOrWhiteSpace(teacherId)) // if the teacher ID is not found in the user's claims, set an error message and reload the grades to display on the page
            {
                ErrorMessage = "Your account is not linked to a teacher ID. Please contact an administrator.";
                await LoadGradesAsync();
                return Page();
            }

            if (string.IsNullOrWhiteSpace(StudentId) || string.IsNullOrWhiteSpace(CourseName) ||
                string.IsNullOrWhiteSpace(Term) || string.IsNullOrWhiteSpace(Grade) ||
                Grade.Trim().Length > 20 || Grade.Any(char.IsControl) || Percentage is < 0 or > 100) // validate the input values for updating a grade; if any of the values are invalid, set an error message and reload the grades to display on the page
            {
                ErrorMessage = "Enter a valid grade and a percentage from 0 to 100.";
                await LoadGradesAsync();
                return Page();
            }

            var gradesFile = Path.Combine(_environment.ContentRootPath, "data", "student-grades.json"); // get the path to the JSON file that stores the student grades
            await GradeFileLock.WaitAsync(); // acquire the semaphore to ensure that only one thread can read/write the grades file at a time
            try // attempt to read the grades file, find the record to update, and write the updated grades back to the file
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

                record.Grade = Grade.Trim(); // update the grade and percentage values for the record and set the last updated date to the current UTC date
                record.Percentage = Percentage; // update the percentage value for the record
                record.LastUpdated = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"); // update the last updated date for the record to the current UTC date in "yyyy-MM-dd" format
                await WriteGradeFileAsync(gradesFile, gradeData); // write the updated grades back to the JSON file
                SuccessMessage = "Grade updated successfully.";
            }
            catch (FileNotFoundException exception) // if the grades file is not found, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The student grades file was not found at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (IOException exception) // if there is an I/O error while reading or writing the grades file, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The student grades file could not be updated at {GradesFile}.", gradesFile);
                ErrorMessage = "The grade could not be saved. Please try again later.";
            }
            catch (UnauthorizedAccessException exception) // if access to the grades file is denied, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "Access to the student grades file was denied at {GradesFile}.", gradesFile);
                ErrorMessage = "The grade could not be saved. Please try again later.";
            }
            catch (JsonException exception) // if there is an error while parsing the JSON in the grades file, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The student grades file contains invalid JSON at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (InvalidDataException exception) // if the grades file contains invalid grade records, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The student grades file contains invalid grade records at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            finally
            {
                GradeFileLock.Release(); // release the semaphore to allow other threads to read/write the grades file
            }

            await LoadGradesAsync(); // reload the grades to display on the page after updating a grade
            return Page();
        }

        private async Task LoadGradesAsync() // method to load the grades from the JSON file and filter them based on the user's role (parent or teacher)
        {
            var gradesFile = Path.Combine(_environment.ContentRootPath, "data", "student-grades.json");

            try // attempt to read the grades file and filter the grades based on the user's role; if there is an error, log the error and set an error message to display on the page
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
            catch (FileNotFoundException exception) // if the grades file is not found, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The student grades file was not found at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (IOException exception) // if there is an I/O error while reading or writing the grades file, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The student grades file could not be read at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (UnauthorizedAccessException exception) // if access to the grades file is denied, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "Access to the student grades file was denied at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (JsonException exception) // if there is an error while parsing the JSON in the grades file, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The student grades file contains invalid JSON at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
            catch (InvalidDataException exception) // if the grades file contains invalid grade records, log the error and set an error message to display on the page
            {
                _logger.LogError(exception, "The student grades file contains invalid grade records at {GradesFile}.", gradesFile);
                ErrorMessage = "Grades are temporarily unavailable. Please try again later.";
            }
        }

        private static async Task<GradeFile> ReadGradeFileAsync(string gradesFile) // method to read the grades from the JSON file and validate the grade records; if the file is not found or contains invalid data, an exception is thrown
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

        private static async Task WriteGradeFileAsync(string gradesFile, GradeFile gradeData) // method to write the updated grades to the JSON file; a temporary file is used to ensure that the original file is not corrupted if an error occurs during the write operation
        {
            var temporaryFile = Path.Combine(Path.GetDirectoryName(gradesFile)!, $"{Guid.NewGuid():N}.tmp"); // create a temporary file in the same directory as the grades file to write the updated grades to
            try
            {
                var json = JsonSerializer.Serialize(gradeData, WriteOptions);
                await System.IO.File.WriteAllTextAsync(temporaryFile, json);
                System.IO.File.Move(temporaryFile, gradesFile, overwrite: true);
            }
            finally // ensure that the temporary file is deleted if it exists, even if an exception occurs during the write operation
            {
                if (System.IO.File.Exists(temporaryFile))
                {
                    System.IO.File.Delete(temporaryFile);
                }
            }
        }

        private sealed class GradeFile // class that represents the structure of the JSON file that stores the student grades; it contains properties for the academic year, term, and a list of student grade records
        {
            public GradeFile()
            {
            }

            public string? AcademicYear { get; set; }
            public string? Term { get; set; }
            public List<StudentGrade?>? Records { get; set; }
        }

        public sealed class StudentGrade // class that represents a single student grade record; it contains properties for the student ID, student name, parent ID, teacher ID, course name, term, grade, percentage, and last updated date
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
