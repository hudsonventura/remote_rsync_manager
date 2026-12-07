using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;
using server.Data;
using server.HostedServices;
using server.Hubs;
using server.Logging;
using server.Models;
using server.Services;
using System.Security.Cryptography;

var builder = WebApplication.CreateBuilder(args);

var workingDirectory = Directory.GetCurrentDirectory();


// Add services to the container.
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    });
builder.Services.AddEndpointsApiExplorer();

// Ensure data directory exists
var dataDirectory = Path.Combine(Directory.GetCurrentDirectory(), "data");
Console.WriteLine($"Data directory: {dataDirectory}");
if (!Directory.Exists(dataDirectory))
{
    Directory.CreateDirectory(dataDirectory);
}

// Configure CORS - Restrict allowed origins with credentials
var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
var defaultOrigins = new[] { "https://localhost:5001", "http://localhost:5000", "http://localhost:5173" };
var allowedOrigins = configuredOrigins.Length > 0 ? configuredOrigins : defaultOrigins;

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials(); // Required for SignalR with authentication
    });
});

// Configure Data Protection
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")))
    .SetApplicationName("Remember");

// Helper function to resolve database paths
string ResolveDbPath(string connectionString)
{
    if (connectionString.StartsWith("Data Source="))
    {
        var dbPath = connectionString.Substring("Data Source=".Length);
        // If path contains "data/", resolve it to the data directory
        if (dbPath.StartsWith("data/") || dbPath.StartsWith("data\\"))
        {
            var fileName = Path.GetFileName(dbPath);
            dbPath = Path.Combine(dataDirectory, fileName);
        }
        // If it's a relative path, make it relative to data directory
        else if (!Path.IsPathRooted(dbPath))
        {
            dbPath = Path.Combine(dataDirectory, dbPath);
        }
        return $"Data Source={dbPath}";
    }
    return connectionString;
}

// Configure Entity Framework Core with SQLite
var connectionString = "Data Source=data/server.db";

builder.Services.AddDbContext<DBContext>(options =>
    options.UseSqlite(ResolveDbPath(connectionString))
           .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)));

// Helper function to generate self-signed certificate
System.Security.Cryptography.X509Certificates.X509Certificate2 GenerateSelfSignedCertificate()
{
    using var rsa = System.Security.Cryptography.RSA.Create(2048);
    var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
        $"CN=localhost",
        rsa,
        System.Security.Cryptography.HashAlgorithmName.SHA256,
        System.Security.Cryptography.RSASignaturePadding.Pkcs1);

    request.CertificateExtensions.Add(
        new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
            System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature |
            System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyEncipherment,
            false));

    request.CertificateExtensions.Add(
        new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
            new System.Security.Cryptography.OidCollection {
                new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1") // Server Authentication
            },
            false));

    var sanBuilder = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
    sanBuilder.AddDnsName("localhost");
    sanBuilder.AddIpAddress(System.Net.IPAddress.Loopback);
    request.CertificateExtensions.Add(sanBuilder.Build());

    var certificate = request.CreateSelfSigned(
        DateTimeOffset.UtcNow.AddDays(-1),
        DateTimeOffset.UtcNow.AddYears(1));

    return certificate;
}

// Run migrations and configure certificate before building the app
using (var dbContext = new DBContext(new DbContextOptionsBuilder<DBContext>()
    .UseSqlite(ResolveDbPath(connectionString))
    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning))
    .Options))
{
    // Apply pending migrations
    try
    {
        Console.WriteLine("Migrating database...");
        dbContext.Database.Migrate();
        Console.WriteLine("Database migrated successfully.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error migrating database: {ex.Message}");
        if (builder.Environment.IsDevelopment())
        {
            throw;
        }
    }

    // Get or create certificate configuration
    var certConfig = dbContext.CertificateConfigs.FirstOrDefault();
    var expectedCertPath = Path.Combine(dataDirectory, "server.pfx");

    if (certConfig == null)
    {
        // Generate random certificate password (32 characters)
        var randomBytes = new byte[16];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(randomBytes);
        }
        var password = Convert.ToBase64String(randomBytes);

        // Generate certificate path
        Console.WriteLine($"Generating certificate path: {dataDirectory}");
        Console.WriteLine($"Certificate path: {expectedCertPath}");
        certConfig = new CertificateConfig
        {
            certificatePath = expectedCertPath,
            certificatePassword = password,
            created_at = DateTime.UtcNow,
            updated_at = DateTime.UtcNow
        };

        dbContext.CertificateConfigs.Add(certConfig);
        dbContext.SaveChanges();

        Console.WriteLine($"Certificate configuration created. Path: {expectedCertPath}");
    }
    else if (certConfig.certificatePath != expectedCertPath)
    {
        // Path in database may come from host or different environment. Reconcile to current environment.
        Console.WriteLine($"Reconciling certificate path from '{certConfig.certificatePath}' to '{expectedCertPath}' for current environment.");
        certConfig.certificatePath = expectedCertPath;
        certConfig.updated_at = DateTime.UtcNow;
        dbContext.SaveChanges();
    }

    // Generate self-signed certificate if it doesn't exist
    if (!File.Exists(certConfig.certificatePath))
    {
        try
        {
            var cert = GenerateSelfSignedCertificate();
            var certBytes = cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12, certConfig.certificatePassword);
            File.WriteAllBytes(certConfig.certificatePath, certBytes);
            Console.WriteLine($"Generated and saved self-signed certificate at: {certConfig.certificatePath}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to generate certificate at {certConfig.certificatePath}: {ex.Message}");
            throw;
        }
    }

    // Configure Kestrel to use the certificate
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ListenAnyIP(int.Parse(Environment.GetEnvironmentVariable("ASPNETCORE_HTTPS_PORT") ?? "5001"), listenOptions =>
        {
            listenOptions.UseHttps(certConfig.certificatePath, certConfig.certificatePassword);
        });
    });

    // Secure permissions on sensitive files (Linux/macOS)
    if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
    {
        try
        {
            if (File.Exists(certConfig.certificatePath))
                File.SetUnixFileMode(certConfig.certificatePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { }
    }
}

// Configure separate SQLite database for logs
var logsConnectionString = "Data Source=data/logs.db";

builder.Services.AddDbContext<LogDbContext>(options =>
    options.UseSqlite(ResolveDbPath(logsConnectionString)));

// Apply migrations to LogDbContext
using (var logContext = new LogDbContext(new DbContextOptionsBuilder<LogDbContext>()
    .UseSqlite(ResolveDbPath(logsConnectionString))
    .Options))
{
    try
    {
        Console.WriteLine("Migrating log database...");
        logContext.Database.Migrate();
        Console.WriteLine("Log database migrations applied successfully.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error migrating log database: {ex.Message}");
        if (builder.Environment.IsDevelopment())
        {
            throw;
        }
    }

    // Backfill lastSuccessfulBackupAt from historical execution logs for existing backup plans
    try
    {
        using var dbContext = new DBContext(new DbContextOptionsBuilder<DBContext>()
            .UseSqlite(ResolveDbPath(connectionString))
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning))
            .Options);
        await BackupExecutionStatusHelper.BackfillLastSuccessfulBackupsAsync(dbContext, logContext);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error backfilling lastSuccessfulBackupAt: {ex.Message}");
    }
}

// Configure JWT Authentication - Get or create JWT configuration from database
string secretKey;
string issuer;
string audience;

using (var dbContext = new DBContext(new DbContextOptionsBuilder<DBContext>()
    .UseSqlite(ResolveDbPath(connectionString))
    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning))
    .Options))
{
    var jwtConfig = dbContext.JwtConfigs.FirstOrDefault();

    if (jwtConfig == null)
    {
        // Generate a secure random JWT secret key (64 bytes = 512 bits)
        var randomBytes = new byte[64];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(randomBytes);
        }
        var generatedSecretKey = Convert.ToBase64String(randomBytes);

        // Create default JWT configuration
        jwtConfig = new JwtConfig
        {
            secretKey = generatedSecretKey,
            issuer = "Remote Rsync Manager",
            audience = "RsyncAppUsers",
            created_at = DateTime.UtcNow,
            updated_at = DateTime.UtcNow
        };

        dbContext.JwtConfigs.Add(jwtConfig);
        dbContext.SaveChanges();

        Console.WriteLine($"JWT configuration created. Issuer: {jwtConfig.issuer}, Audience: {jwtConfig.audience}");
    }

    secretKey = jwtConfig.secretKey;
    issuer = jwtConfig.issuer;
    audience = jwtConfig.audience;

    // Seed default admin user if it doesn't exist
    var adminUser = dbContext.Users.FirstOrDefault(u => u.username == "admin");
    if (adminUser == null)
    {
        var adminPasswordHash = AuthService.HashPassword("admin");
        adminUser = new User
        {
            id = Guid.NewGuid(),
            username = "admin",
            email = "admin@rsync-manager.local",
            passwordHash = adminPasswordHash,
            isAdmin = true,
            isActive = true,
            securityStamp = Guid.NewGuid().ToString(),
            createdAt = DateTime.UtcNow
        };

        dbContext.Users.Add(adminUser);
        dbContext.SaveChanges();

        Console.WriteLine("Default admin user created. Username: admin");
    }

    if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
    {
        try
        {
            var serverDbPath = Path.Combine(dataDirectory, "server.db");
            if (File.Exists(serverDbPath))
                File.SetUnixFileMode(serverDbPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var logsDbPath = Path.Combine(dataDirectory, "logs.db");
            if (File.Exists(logsDbPath))
                File.SetUnixFileMode(logsDbPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { }
    }
}

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = issuer,
        ValidAudience = audience,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey))
    };
    
    options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
    {
        OnTokenValidated = async context =>
        {
            var db = context.HttpContext.RequestServices.GetRequiredService<DBContext>();
            var userIdClaim = context.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdClaim, out var userId))
            {
                context.Fail("Invalid user identifier claim.");
                return;
            }

            var user = await db.Users.FindAsync(userId);
            if (user == null || !user.isActive)
            {
                context.Fail("User is inactive or deleted.");
                return;
            }

            var tokenStamp = context.Principal?.FindFirst("security_stamp")?.Value;
            if (!string.IsNullOrEmpty(tokenStamp) && !string.IsNullOrEmpty(user.securityStamp))
            {
                if (tokenStamp != user.securityStamp)
                {
                    context.Fail("Security stamp mismatch. Session invalidated.");
                    return;
                }
            }
        },
        OnMessageReceived = context =>
        {
            var path = context.HttpContext.Request.Path;
            
            // If the request is for the SignalR hub
            if (path.StartsWithSegments("/hubs"))
            {
                // Try to get token from query string (for WebSocket connections)
                var accessToken = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken))
                {
                    context.Token = accessToken;
                }
                // If not in query string, try Authorization header (SignalR client sends it)
                else
                {
                    var authHeader = context.Request.Headers["Authorization"].ToString();
                    if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer "))
                    {
                        context.Token = authHeader.Substring("Bearer ".Length).Trim();
                    }
                }
            }
            return Task.CompletedTask;
        }
    };
});

builder.Services.AddAuthorization();

// Register custom logger provider
// Clear default providers and add custom logger
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new CustomLoggerProvider());

// Register application services
builder.Services.AddSingleton<ISecretProtectionService, SecretProtectionService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IJwtService, JwtService>();
builder.Services.AddSingleton<ITokenStore, TokenStore>();
builder.Services.AddScoped<BackupPlanExecutor>();
builder.Services.AddSingleton<ExtensionProcessTracker>();
builder.Services.AddScoped<ExtensionExecutor>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<ITelegramService, TelegramService>();
builder.Services.AddSingleton<TerminalService>();

// Register SignalR with options
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.MaximumReceiveMessageSize = 1024 * 1024; // 1MB
    options.StreamBufferCapacity = 10;
});

// Register hosted services
builder.Services.AddHostedService<BackupRunner>();
builder.Services.AddHostedService<ExtensionRunner>();
builder.Services.AddHostedService<LogRetentionService>();
builder.Services.AddHostedService<TelegramHostedService>();

var app = builder.Build();

// Configure the HTTP request pipeline.
// CORS must be before UseHttpsRedirection
app.UseCors();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
    // Disable HTTPS redirection in development to allow HTTP requests
    // app.UseHttpsRedirection();
}
else
{
    app.UseHttpsRedirection();
}

// Serve static files from wwwroot (React app build)
// This should be early but API routes will still take precedence via endpoint routing
app.UseStaticFiles();

// Log static files configuration for debugging
var wwwrootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
var logger = app.Services.GetRequiredService<ILogger<Program>>();
if (Directory.Exists(wwwrootPath))
{
    var files = Directory.GetFiles(wwwrootPath, "*", SearchOption.AllDirectories);
    logger.LogInformation("Static files enabled. Serving from: {Path} ({Count} files found)", wwwrootPath, files.Length);
}
else
{
    logger.LogWarning("wwwroot directory not found at: {Path}. Static files may not be served.", wwwrootPath);
}

app.UseAuthentication();
app.UseAuthorization();

// Map SignalR hubs
app.MapHub<TerminalHub>("/hubs/terminal");

// Map API controllers
app.MapControllers();

// Fallback to index.html for client-side routing (SPA)
// This must be last so all non-API routes serve the React app
app.MapFallbackToFile("index.html");


// Protected endpoint example
app.MapGet("/api/protected", () =>
{
    return Results.Ok(new { message = "This is a protected endpoint", timestamp = DateTime.UtcNow });
})
.RequireAuthorization()
.WithName("GetProtectedData");



app.Run();
