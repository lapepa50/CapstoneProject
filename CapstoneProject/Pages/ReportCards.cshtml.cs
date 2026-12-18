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
    private const long MaxUploadBytes = 10485760; // maximum allowed upload size for report card images, set to 10 MB (10 * 1024 * 1024 bytes)
    private const int RequestOverheadBytes = 65536; // overhead bytes for the HTTP request, set to 64 KB (64 * 1024 bytes)
    private static readonly SemaphoreSlim StorageLock = new(1, 1); // semaphore to ensure that only one thread can access the report card storage at a time, preventing race conditions and data corruption when multiple users upload report cards simultaneously
    private readonly IWebHostEnvironment _environment; // reference to the web hosting environment to access the content root path for locating the report card storage directory and metadata file
    private readonly ILogger<ReportCardsModel> _logger; // reference to the logger for logging errors and information related to report card processing

    public ReportCardsModel(IWebHostEnvironment environment, ILogger<ReportCardsModel> logger) // constructor that initializes the ReportCardsModel with the web hosting environment and logger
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
    public IFormFile? Image { get; set; } // property to hold the uploaded report card image file, which is required for the upload process

    public IReadOnlyList<StudentOption> Students { get; private set; } = Array.Empty<StudentOption>(); // property to hold the list of students associated with the current user (teacher or parent), which is populated by reading the student grades JSON file and filtering based on the user's role and claims
    public IReadOnlyList<string> Terms { get; private set; } = Array.Empty<string>(); // property to hold the list of unique terms associated with the students, which is populated by extracting the terms from the student records and sorting them in ascending order
    public IReadOnlyList<ReportCard> ReportCards { get; private set; } = Array.Empty<ReportCard>(); // property to hold the list of report card records, which is populated by reading the report card metadata JSON file and filtering based on the students associated with the current user (teacher or parent)
    public string? ErrorMessage { get; private set; } 
    public string? SuccessMessage { get; private set; }

    private string ReportCardDirectory => Path.Combine(_environment.ContentRootPath, "data", "report-cards"); // property to hold the path to the report card storage directory, which is constructed by combining the content root path of the web hosting environment with the "data/report-cards" subdirectory
    private string ImageDirectory => Path.Combine(ReportCardDirectory, "images"); // property to hold the path to the report card image storage directory, which is constructed by combining the report card storage directory with the "images" subdirectory
    private string MetadataFile => Path.Combine(ReportCardDirectory, "report-cards.json"); // property to hold the path to the report card metadata JSON file, which is constructed by combining the report card storage directory with the "report-cards.json" file name

    public async Task OnGetAsync()
    {
        await LoadPageDataAsync(); // method that handles the GET request for the ReportCards page; it loads the student and report card data for display on the page, and sets any error messages if issues occur during data loading
    }

    public async Task<IActionResult> OnPostUploadAsync() // method that handles the POST request for uploading a report card image; it validates the input data, saves the uploaded image to the storage directory, updates the report card metadata JSON file, and sets success or error messages for display on the page
    {
        if (!User.IsInRole("teacher")) // if the current user does not have the "teacher" role, return a 403 Forbidden status code to indicate that they are not authorized to upload report card images
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        await LoadPageDataAsync(); // load the student and report card data for display on the page, and set any error messages if issues occur during data loading
        if (!string.IsNullOrWhiteSpace(ErrorMessage)) // if there is an error message set during data loading, return the page with the error message displayed to inform the user of the issue
        {
            return Page();
        }

        if (!ModelState.IsValid) // if the model state is not valid, set an error message to inform the user that they need to select a student, term, and report card image before uploading
        {
            ErrorMessage = "Select a student, term, and report card image before uploading.";
            return Page();
        }

        var student = Students.FirstOrDefault(candidate => // find the student record that matches the selected StudentId, ignoring case differences; this ensures that the uploaded report card image is associated with a valid student
            string.Equals(candidate.Id, StudentId, StringComparison.OrdinalIgnoreCase)); // retrieve the student record that matches the selected StudentId from the list of students associated with the current user (teacher or parent); this ensures that the uploaded report card image is linked to a valid student in the system
        if (student is null || !student.Terms.Contains(Term!, StringComparer.OrdinalIgnoreCase)) // if the student record is not found or the selected term is not associated with the student, set an error message to inform the user that they need to select a valid student and term from the list
        {
            ErrorMessage = "Select a valid student and term from the list.";
            return Page();
        }

        if (Image!.Length == 0 || Image.Length > MaxUploadBytes) // if the uploaded image file is empty or exceeds the maximum allowed upload size, set an error message to inform the user that the image must be at most 10 MB and cannot be empty
        {
            ErrorMessage = "The image must be at most 10 MB and cannot be empty.";
            return Page();
        }

        var extension = Path.GetExtension(Image.FileName).ToLowerInvariant(); // retrieve the file extension of the uploaded image file and convert it to lowercase for consistent validation; this ensures that the uploaded image is in a supported format (PNG or JPEG) regardless of the case of the file extension
        if (extension is not (".png" or ".jpg" or ".jpeg") || !await HasValidImageSignatureAsync(Image, extension)) // if the uploaded image file does not have a supported extension (PNG or JPEG) or does not have a valid image signature, set an error message to inform the user that they need to upload a valid PNG or JPEG image
        {
            ErrorMessage = "Upload a valid PNG or JPEG image.";
            return Page();
        }

        await StorageLock.WaitAsync(); // acquire the semaphore lock to ensure that only one thread can access the report card storage at a time
        string? savedImagePath = null; // initialize a variable to hold the path of the saved report card image; this will be used to delete the image if an error occurs during the upload process
        try
        {
            Directory.CreateDirectory(ImageDirectory); // create the report card image storage directory if it does not already exist; this ensures that the uploaded image can be saved to the correct location without encountering a directory not found error
            var reports = await ReadReportCardsAsync(); // read the existing report card metadata from the JSON file to get the current list of report card records; this allows the new report card record to be added to the list and saved back to the metadata file
            var id = Guid.NewGuid(); // generate a new unique identifier for the uploaded report card image; this ensures that each report card image has a unique ID for tracking and retrieval purposes
            var storedExtension = extension == ".jpeg" ? ".jpg" : extension; // normalize the file extension to ".jpg" if the uploaded image has a ".jpeg" extension; this ensures consistency in the stored file extensions for JPEG images
            savedImagePath = Path.Combine(ImageDirectory, $"{id:N}{storedExtension}"); // construct the full path for saving the uploaded report card image by combining the image storage directory with the unique ID and normalized file extension; this ensures that the image is saved with a unique name to avoid overwriting existing images

            await using (var destination = new FileStream(savedImagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) // create a new file stream for writing the uploaded report card image to the specified path; this ensures that the image is saved to the correct location without allowing other processes to access the file while it is being written
            {
                await Image.CopyToAsync(destination);
            }

            reports.Add(new ReportCard // create a new report card record with the generated ID, selected student ID, student name, selected term, current UTC timestamp for the upload time, and the normalized file extension
            {
                Id = id,
                StudentId = student.Id,
                StudentName = student.Name,
                Term = Term!.Trim(),
                UploadedAt = DateTimeOffset.UtcNow,
                Extension = storedExtension
            });
            await WriteReportCardsAsync(reports); // write the updated list of report card records back to the metadata JSON file; this ensures that the new report card record is persisted and can be retrieved later for display or download
            SuccessMessage = "Report card image uploaded.";
        }
        catch (IOException exception) // if there is an I/O error while saving the report card image or writing the metadata file, log the error and set an error message to display on the page; also delete the incomplete image file if it was created
        {
            _logger.LogError(exception, "The report card image could not be saved.");
            ErrorMessage = "The report card image could not be saved. Please try again later.";
            DeleteIncompleteImage(savedImagePath);
        }
        catch (UnauthorizedAccessException exception) // if access to the report card storage is denied while saving the image or writing the metadata file, log the error and set an error message to display on the page; also delete the incomplete image file if it was created
        {
            _logger.LogError(exception, "Access to report card storage was denied.");
            ErrorMessage = "The report card image could not be saved. Please try again later.";
            DeleteIncompleteImage(savedImagePath);
        }
        catch (JsonException exception) // if there is an error while reading or writing the report card metadata JSON file, log the error and set an error message to display on the page; also delete the incomplete image file if it was created
        {
            _logger.LogError(exception, "The report card metadata could not be read or written.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
            DeleteIncompleteImage(savedImagePath);
        }
        catch (InvalidDataException exception) // if the report card metadata JSON file contains invalid records, log the error and set an error message to display on the page; also delete the incomplete image file if it was created
        {
            _logger.LogError(exception, "The report card metadata contains invalid records.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
            DeleteIncompleteImage(savedImagePath);
        }
        finally
        {
            StorageLock.Release(); // release the semaphore lock to allow other threads to access the report card storage after the upload process is complete, regardless of whether it succeeded or failed
        }

        await LoadPageDataAsync(); // reload the student and report card data for display on the page after the upload process, and set any error messages if issues occur during data loading
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(string id) // method that handles the POST request for deleting a report card image; it validates the input data, removes the report card record from the metadata JSON file, deletes the associated image file, and sets success or error messages for display on the page
    {
        if (!User.IsInRole("teacher")) // if the current user does not have the "teacher" role, return a 403 Forbidden status code to indicate that they are not authorized to delete report card images
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!Guid.TryParse(id, out var reportCardId)) // if the provided report card ID is not a valid GUID, return a 404 Not Found status code to indicate that the requested report card does not exist
        {
            return NotFound();
        }

        await StorageLock.WaitAsync(); // acquire the semaphore lock to ensure that only one thread can access the report card storage at a time during the deletion process, preventing race conditions and data corruption when multiple users attempt to delete report cards simultaneously
        string? stagedImagePath = null;
        string? imagePath = null;
        try
        {
            var reports = await ReadReportCardsAsync(); // read the existing report card metadata from the JSON file to get the current list of report card records; this allows the specified report card record to be located and removed from the list
            var reportCard = reports.FirstOrDefault(record => record.Id == reportCardId); // find the report card record that matches the specified report card ID; this ensures that the correct report card is deleted from the metadata and its associated image file is removed from storage
            if (reportCard is null)
            {
                return NotFound();
            }

            imagePath = Path.Combine(ImageDirectory, $"{reportCard.Id:N}{reportCard.Extension}"); // construct the full path to the report card image file associated with the report card record that is being deleted
            if (System.IO.File.Exists(imagePath))
            {
                stagedImagePath = Path.Combine(ImageDirectory, $"{Guid.NewGuid():N}.deleting"); // create a temporary path for the report card image file to be moved to before deletion
                System.IO.File.Move(imagePath, stagedImagePath); // move the report card image file to the temporary staged path before deletion; this allows for recovery of the image file if an error occurs during the deletion process, preventing data loss
            }

            reports.Remove(reportCard); // remove the report card record from the list of report card records in memory
            await WriteReportCardsAsync(reports);

            if (stagedImagePath is not null) // if the report card image file was successfully moved to the temporary staged path, attempt to delete the staged image file to complete the deletion process
            {
                try
                {
                    System.IO.File.Delete(stagedImagePath);
                }
                catch (IOException exception)
                {
                    _logger.LogWarning(exception, "The deleted report card image could not be cleaned up at {ImagePath}.", stagedImagePath);
                    SuccessMessage = "Report card removed. Its image file could not be cleaned up.";
                }
                catch (UnauthorizedAccessException exception)
                {
                    _logger.LogWarning(exception, "Access was denied while cleaning up the deleted report card image at {ImagePath}.", stagedImagePath);
                    SuccessMessage = "Report card removed. Its image file could not be cleaned up.";
                }
            }

            SuccessMessage ??= "Report card deleted.";
        }
        catch (IOException exception) // if there is an I/O error while deleting the report card image or writing the metadata file, log the error and set an error message to display on the page; also restore the staged image file if it was moved
        {
            _logger.LogError(exception, "The report card {ReportCardId} could not be deleted.", reportCardId);
            ErrorMessage = "The report card could not be deleted. Please try again later.";
            RestoreStagedImage(stagedImagePath, imagePath);
        }
        catch (UnauthorizedAccessException exception) // if access to the report card storage is denied while deleting the image or writing the metadata file, log the error and set an error message to display on the page; also restore the staged image file if it was moved
        {
            _logger.LogError(exception, "Access to report card storage was denied while deleting {ReportCardId}.", reportCardId);
            ErrorMessage = "The report card could not be deleted. Please try again later.";
            RestoreStagedImage(stagedImagePath, imagePath);
        }
        catch (JsonException exception) // if there is an error while reading or writing the report card metadata JSON file, log the error and set an error message to display on the page; also restore the staged image file if it was moved
        {
            _logger.LogError(exception, "The report card metadata could not be read or written while deleting {ReportCardId}.", reportCardId);
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
            RestoreStagedImage(stagedImagePath, imagePath);
        }
        catch (InvalidDataException exception) // if the report card metadata JSON file contains invalid records, log the error and set an error message to display on the page; also restore the staged image file if it was moved
        {
            _logger.LogError(exception, "The report card metadata contains invalid records.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
            RestoreStagedImage(stagedImagePath, imagePath);
        }
        finally
        {
            StorageLock.Release(); // release the semaphore lock to allow other threads to access the report card storage after the deletion process is complete, regardless of whether it succeeded or failed
        }

        await LoadPageDataAsync(); // reload the student and report card data for display on the page after the deletion process, and set any error messages if issues occur during data loading
        return Page();
    }

    public async Task<IActionResult> OnGetImageAsync(string id) // method that handles the GET request for retrieving a report card image; it validates the input data, checks the user's authorization to access the requested report card, and returns the image file if found and authorized
    {
        if (!Guid.TryParse(id, out var reportCardId)) // if the provided report card ID is not a valid GUID, return a 404 Not Found status code to indicate that the requested report card does not exist
        {
            return NotFound();
        }

        try // attempt to read the report card metadata and retrieve the requested report card image; if any errors occur during this process, log the error and return a 500 Internal Server Error status code
        {
            var records = await ReadReportCardsAsync();
            var reportCard = records.FirstOrDefault(record => record.Id == reportCardId);
            if (reportCard is null || !IsSupportedExtension(reportCard.Extension))
            {
                return NotFound();
            }

            if (User.IsInRole("parent"))
            {
                var parentId = User.FindFirst("parentId")?.Value; // retrieve the parent ID claim from the current user's claims to verify that they are authorized to access the requested report card image
                if (string.IsNullOrWhiteSpace(parentId)) // if the parent ID claim is missing or empty, return a 403 Forbidden status code to indicate that the user is not authorized to access the requested report card image
                {
                    return Forbid();
                }

                var students = await ReadStudentsAsync(); // read the student records from the student grades JSON file to verify that the requested report card belongs to a student associated with the current parent user
                if (!students.Any(student => // check if any student record matches the requested report card's student ID and the current parent's ID, ignoring case differences
                        string.Equals(student.Id, reportCard.StudentId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(student.ParentId, parentId, StringComparison.OrdinalIgnoreCase)))
                {
                    return NotFound();
                }
            }

            var imagePath = Path.Combine(ImageDirectory, $"{reportCard.Id:N}{reportCard.Extension}"); // construct the full path to the report card image file associated with the requested report card record
            if (!System.IO.File.Exists(imagePath))
            {
                return NotFound();
            }

            var contentType = reportCard.Extension == ".png" ? "image/png" : "image/jpeg"; // determine the content type based on the report card's file extension
            return PhysicalFile(imagePath, contentType);
        }
        catch (IOException exception) // if there is an I/O error while reading the report card image or metadata file, log the error and return a 500 Internal Server Error status code to indicate that the server encountered an unexpected condition that prevented it from fulfilling the request
        {
            _logger.LogError(exception, "The report card image {ReportCardId} could not be read.", reportCardId);
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
        catch (UnauthorizedAccessException exception) // if access to the report card storage is denied while reading the image or metadata file, log the error and return a 500 Internal Server Error status code to indicate that the server encountered an unexpected condition that prevented it from fulfilling the request
        {
            _logger.LogError(exception, "Access to report card storage was denied.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
        catch (JsonException exception) // if there is an error while reading or parsing the report card metadata JSON file, log the error and return a 500 Internal Server Error status code to indicate that the server encountered an unexpected condition that prevented it from fulfilling the request
        {
            _logger.LogError(exception, "The report card metadata could not be read.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
        catch (InvalidDataException exception) // if the report card metadata JSON file contains invalid records, log the error and return a 500 Internal Server Error status code to indicate that the server encountered an unexpected condition that prevented it from fulfilling the request
        {
            _logger.LogError(exception, "The report card metadata contains invalid records.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    private async Task LoadPageDataAsync() // method that loads the student and report card data for display on the ReportCards page; it reads the student grades JSON file and report card metadata JSON file, filters the data based on the current user's role and claims, and sets any error messages if issues occur during data loading
    {
        try
        {
            var students = await ReadStudentsAsync(); // read the student records from the student grades JSON file to populate the list of students associated with the current user (teacher or parent)
            if (User.IsInRole("parent"))
            {
                var parentId = User.FindFirst("parentId")?.Value; // retrieve the parent ID claim from the current user's claims to filter the student records and ensure that only students associated with the current parent user are displayed on the page
                if (string.IsNullOrWhiteSpace(parentId))
                {
                    ErrorMessage = "Your account is not linked to a student. Please contact an administrator.";
                    return;
                }

                students = students 
                    .Where(student => string.Equals(student.ParentId, parentId, StringComparison.OrdinalIgnoreCase)) // filter the student records to include only those that match the current parent's ID, ignoring case differences
                    .ToList();
            }

            Students = students;
            Terms = Students.SelectMany(student => student.Terms) // extract the unique terms associated with the students, ignoring case differences, and sort them in ascending order for display on the page
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(term => term, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var studentIds = Students.Select(student => student.Id).ToHashSet(StringComparer.OrdinalIgnoreCase); // create a hash set of student IDs associated with the current user (teacher or parent) to filter the report card records and ensure that only report cards for those students are displayed on the page
            ReportCards = (await ReadReportCardsAsync()) // read the report card metadata from the JSON file and filter the records to include only those that match the student IDs associated with the current user (teacher or parent), ignoring case differences; then sort the filtered report card records in descending order based on the upload timestamp for display on the page
                .Where(report => studentIds.Contains(report.StudentId))
                .OrderByDescending(report => report.UploadedAt)
                .ToList();
        }
        catch (FileNotFoundException exception) // if the student grades JSON file is not found, log the error and set an error message to display on the page to inform the user that report cards are temporarily unavailable
        {
            _logger.LogError(exception, "The student grades file was not found.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
        catch (IOException exception) // if there is an I/O error while reading the student grades or report card metadata files, log the error and set an error message to display on the page to inform the user that report cards are temporarily unavailable
        {
            _logger.LogError(exception, "Report card data could not be read.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
        catch (UnauthorizedAccessException exception) // if access to the student grades or report card metadata files is denied, log the error and set an error message to display on the page to inform the user that report cards are temporarily unavailable
        {
            _logger.LogError(exception, "Access to report card data was denied.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
        catch (JsonException exception) // if there is an error while reading or parsing the student grades or report card metadata JSON files, log the error and set an error message to display on the page to inform the user that report cards are temporarily unavailable
        {
            _logger.LogError(exception, "Report card or grade data contains invalid JSON.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
        catch (InvalidDataException exception) // if the student grades or report card metadata JSON files contain invalid records, log the error and set an error message to display on the page to inform the user that report cards are temporarily unavailable
        {
            _logger.LogError(exception, "Report card or grade data contains invalid records.");
            ErrorMessage = "Report cards are temporarily unavailable. Please try again later.";
        }
    }

    private async Task<IReadOnlyList<StudentOption>> ReadStudentsAsync() // method that reads the student grades JSON file and returns a list of StudentOption objects representing the students associated with the current user (teacher or parent)
    {
        var gradesPath = Path.Combine(_environment.ContentRootPath, "data", "student-grades.json");
        var json = await System.IO.File.ReadAllTextAsync(gradesPath);
        var gradeFile = JsonSerializer.Deserialize<GradeFile>(json, JsonOptions); // deserialize the JSON content of the student grades file into a GradeFile object, which contains a list of GradeRecord objects representing individual student records
        if (gradeFile?.Records is null || gradeFile.Records.Any(record =>
                record is null || string.IsNullOrWhiteSpace(record.StudentId) ||
                string.IsNullOrWhiteSpace(record.StudentName) || string.IsNullOrWhiteSpace(record.ParentId) ||
                string.IsNullOrWhiteSpace(record.Term)))
        {
            throw new InvalidDataException("The student grades file does not contain valid student records.");
        }

        return gradeFile.Records // filter the list of GradeRecord objects to include only those that have valid StudentId, StudentName, ParentId, and Term properties, ignoring case differences; then group the filtered records by StudentId and create a new StudentOption object for each group, which contains the student's ID, name, parent ID, and a list of unique terms associated with the student; finally, sort the list of StudentOption objects in ascending order based on the student's name for display on the page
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

    private async Task<List<ReportCard>> ReadReportCardsAsync() // method that reads the report card metadata JSON file and returns a list of ReportCard objects representing the report card records stored in the system
    {
        if (!System.IO.File.Exists(MetadataFile)) // if the report card metadata JSON file does not exist, return an empty list of ReportCard objects to indicate that there are no report card records currently stored in the system
        {
            return new List<ReportCard>();
        }

        var json = await System.IO.File.ReadAllTextAsync(MetadataFile); // read the content of the report card metadata JSON file into a string variable for deserialization
        var metadata = JsonSerializer.Deserialize<ReportCardFile>(json, JsonOptions); // deserialize the JSON content of the report card metadata file into a ReportCardFile object, which contains a list of ReportCard objects representing individual report card records
        if (metadata?.Records is null || metadata.Records.Any(record =>
                record is null || record.Id == Guid.Empty || string.IsNullOrWhiteSpace(record.StudentId) ||
                string.IsNullOrWhiteSpace(record.StudentName) || string.IsNullOrWhiteSpace(record.Term) ||
                !IsSupportedExtension(record.Extension)))
        {
            throw new InvalidDataException("The report card metadata file contains invalid records.");
        }

        return metadata.Records.Cast<ReportCard>().ToList(); // filter the list of ReportCard objects to include only those that have valid Id, StudentId, StudentName, Term, and Extension properties, ignoring case differences; then return the filtered list of ReportCard objects for display on the page
    }

    private async Task WriteReportCardsAsync(List<ReportCard> records) // method that writes the updated list of ReportCard objects to the report card metadata JSON file, ensuring that the write operation is atomic and does not result in data corruption if an error occurs during the process
    {
        var temporaryFile = Path.Combine(ReportCardDirectory, $"{Guid.NewGuid():N}.tmp"); // create a temporary file path for writing the updated report card metadata; this ensures that the write operation is atomic and does not overwrite the existing metadata file until the write is successful
        try
        {
            var json = JsonSerializer.Serialize(new ReportCardFile { Records = records }, new JsonSerializerOptions { WriteIndented = true }); // serialize the updated list of ReportCard objects into a JSON string with indentation for readability; this prepares the data for writing to the temporary file
            await System.IO.File.WriteAllTextAsync(temporaryFile, json); // write the serialized JSON string to the temporary file; this ensures that the updated report card metadata is saved to disk without affecting the existing metadata file until the write is successful
            System.IO.File.Move(temporaryFile, MetadataFile, overwrite: true); // move the temporary file to the final metadata file path, overwriting the existing metadata file if it exists
        }
        finally // check if the temporary file still exists and delete it to clean up any leftover temporary files in case of an error during the write operation
        {
            if (System.IO.File.Exists(temporaryFile))
            {
                System.IO.File.Delete(temporaryFile);
            }
        }
    }

    private static async Task<bool> HasValidImageSignatureAsync(IFormFile image, string extension) // method that checks if the uploaded image file has a valid signature based on its file extension (PNG or JPEG)
    {
        var expectedHeader = extension == ".png" 
            ? new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A } // PNG file signature
            : new byte[] { 0xFF, 0xD8, 0xFF }; // JPEG file signature
        if (image.Length < expectedHeader.Length) // if the uploaded image file is smaller than the expected header length for its file type, return false to indicate that it does not have a valid signature
        {
            return false;
        }

        await using var stream = image.OpenReadStream(); // open a read-only stream for the uploaded image file to read its contents and check the file signature
        var header = new byte[expectedHeader.Length]; // create a byte array to hold the header bytes read from the uploaded image file for comparison with the expected signature
        var bytesRead = await stream.ReadAsync(header); // read the header bytes from the uploaded image file into the header byte array and store the number of bytes read
        return bytesRead == expectedHeader.Length && header.SequenceEqual(expectedHeader); // return true if the number of bytes read matches the expected header length and the header bytes match the expected signature for the file type
    }

    private void DeleteIncompleteImage(string? imagePath) // method that attempts to delete an incomplete report card image file if it exists, logging any errors that occur during the deletion process
    {
        if (imagePath is null || !System.IO.File.Exists(imagePath)) // if the provided image path is null or the file does not exist, return early to avoid attempting to delete a non-existent file
        {
            return;
        }

        try // attempt to delete the incomplete report card image file at the specified path, logging any exceptions that occur during the deletion process to provide information about potential issues with file access or permissions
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

    private void RestoreStagedImage(string? stagedImagePath, string? imagePath) // method that attempts to restore a staged report card image file to its original location if it was moved during the deletion process, logging any errors that occur during the restoration process
    {
        if (stagedImagePath is null || imagePath is null || !System.IO.File.Exists(stagedImagePath)) // if the provided staged image path is null or the file does not exist, return early to avoid attempting to restore a non-existent file
        {
            return;
        }

        try // attempt to move the staged report card image file back to its original location, logging any exceptions that occur during the restoration process to provide information about potential issues with file access or permissions
        {
            System.IO.File.Move(stagedImagePath, imagePath);
        }
        catch (IOException exception)
        {
            _logger.LogError(exception, "The staged report card image could not be restored to {ImagePath}.", imagePath);
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogError(exception, "Access was denied while restoring the staged report card image to {ImagePath}.", imagePath);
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
