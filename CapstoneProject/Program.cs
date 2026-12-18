using Microsoft.AspNetCore.Authentication.Cookies;
using System.Text.Json;

const string AppVersion = "1.0.0"; // application version constant used in health check responses

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddControllersWithViews();
builder.Services.AddHealthChecks();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options => options.LoginPath = "/Login");

var app = builder.Build();
var healthLogPath = Path.Combine(app.Environment.ContentRootPath, "logs", "app.log"); // path to the health log file
var healthLogLock = new SemaphoreSlim(1, 1); // semaphore to ensure thread-safe access to the health log file

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/api/health", async (CancellationToken cancellationToken) => // health check route that returns the app version, timestamp, and free disk space
{
    var driveRoot = Path.GetPathRoot(AppContext.BaseDirectory); // gets the root directory of the application base directory
    var drive = new DriveInfo(driveRoot); // creates a DriveInfo object for the root directory to get disk space information
    var health = new // anonymous object to hold the health check result
    {
        status = "Healthy",
        appVersion = AppVersion,
        timestamp = DateTime.UtcNow,
        diskFreeSpaceBytes = drive.AvailableFreeSpace
    };
    var healthJson = JsonSerializer.Serialize(health); // serializes the health check result to JSON
    var logDirectory = Path.GetDirectoryName(healthLogPath) // gets the directory of the health log file path
        ?? throw new InvalidOperationException("The health log path has no directory.");

    await healthLogLock.WaitAsync(cancellationToken); // acquires the semaphore lock to ensure thread-safe access to the health log file
    try
    {
        Directory.CreateDirectory(logDirectory); // ensure the log directory exists
        await File.AppendAllTextAsync(healthLogPath, healthJson + Environment.NewLine, cancellationToken); // append the health check result to the log file
    }
    finally
    {
        healthLogLock.Release(); // releases the semaphore lock
    }

    return Results.Json(health); // returns the health check result as JSON
});

app.MapStaticAssets();
app.MapRazorPages()
   .WithStaticAssets();
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
