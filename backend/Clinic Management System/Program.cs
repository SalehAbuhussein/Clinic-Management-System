using Clinic_Business.Interfaces;
using Clinic_Business.Repositories;
using Clinic_DataAccess;
using Clinic_Management_System.Authorization.Appointment;
using Clinic_Management_System.Authorization.Leave;
using Clinic_Management_System.Authorization.Patient;
using Clinic_Management_System.Authorization.People;
using Clinic_Management_System.Authorization.Users;
using Clinic_Management_System.Authorization.VisitRecord;
using Clinic_Management_System.Options;
using Clinic_Management_System.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
// ✅ NEW (Rate limiting)
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? throw new InvalidOperationException("The Jwt configuration section is missing.");
var connectionString = builder.Configuration.GetConnectionString("Clinic") ?? throw new InvalidOperationException("ConnectionStrings:Clinic is not configured. run dotnet user-secrets set.");

clsDataAccessSettings.ConnectionString = connectionString;

// ===============================
// 0) Options 
// ===============================

builder.Services.AddOptions<JwtOptions>()
    .Bind(builder.Configuration.GetSection(JwtOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

// ===============================
// 1) Authentication (JWT Bearer)
// ===============================
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // TokenValidationParameters define how incoming JWTs will be validated.
        options.TokenValidationParameters = new TokenValidationParameters
        {
            // Ensures the token was issued by a trusted issuer.
            ValidateIssuer = true,

            // Ensures the token is intended for this API (audience check).
            ValidateAudience = true,

            // Ensures the token has not expired.
            ValidateLifetime = true,

            // Ensures the token signature is valid and was signed by the API.
            ValidateIssuerSigningKey = true,

            // The expected issuer value (must match the issuer used when creating the JWT).
            ValidIssuer = jwtOptions.Issuer,

            // The expected audience value (must match the audience used when creating the JWT).
            ValidAudience = jwtOptions.Audience,

            // The secret key used to validate the JWT signature.
            // This must be the same key used when generating the token.
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.Key))
        };
    });

builder.Services.AddCors(options =>
{
    options.AddPolicy("ClinicApiCorsPolicy", policy =>
    {
        policy
            .WithOrigins(
                "https://localhost:7180",
                "http://localhost:5124"
            )
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

// ===============================
// 2) Authorization
// ===============================
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("PersonOwnerOrAuthorized",
        policy => policy.Requirements.Add(new PersonOwnerOrAuthorizedRequirement()));
    options.AddPolicy("CanDoctorViewAppointment",
        policy => policy.Requirements.Add(new CanDoctorViewAppointmentRequirement()));
    options.AddPolicy("ManageVisitRecord",
        policy => policy.Requirements.Add(new ManageVisitRecordRequirement()));
    options.AddPolicy("ViewVisitRecord",
        policy => policy.Requirements.Add(new ViewVisitRecordRequirement()));
    options.AddPolicy("ViewLeave",
        policy => policy.Requirements.Add(new ViewLeaveRequirement()));
    options.AddPolicy("UpdateLeave",
        policy => policy.Requirements.Add(new UpdateLeaveRequirement()));
    options.AddPolicy("ManageAccount",
        policy => policy.Requirements.Add(new ManageAccountRequirement()));
    options.AddPolicy("DeleteAccount",
        policy => policy.Requirements.Add(new DeleteAccountRequirement()));
    options.AddPolicy("ViewPatient",
        policy => policy.Requirements.Add(new ViewPatientRequirement()));
});
builder.Services.AddScoped<IAuthorizationHandler, PersonOwnerOrAuthorizedHandler>();
builder.Services.AddScoped<IAuthorizationHandler, CanDoctorViewAppointmentHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ManageVisitRecordHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ViewVisitRecordHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ViewLeaveHandler>();
builder.Services.AddScoped<IAuthorizationHandler, UpdateLeaveHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ManageAccountHandler>();
builder.Services.AddScoped<IAuthorizationHandler, DeleteAccountHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ViewPatientHandler>();
builder.Services.AddScoped<IStatsRepository, StatsRepository>();
builder.Services.AddScoped<ILeaveRepository, LeaveRepository>();
builder.Services.AddScoped<IAuditRepository, AuditRepository>();

// ===============================
// 2.1) Services
// ===============================
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IMedicineRepository, MedicineRepository>();
builder.Services.AddScoped<IPatientRepository, PatientRepository>();
builder.Services.AddScoped<IDoctorRepository, DoctorRepository>();
builder.Services.AddScoped<IAppointmentRepository, AppointmentRepository>();
builder.Services.AddScoped<IVisitRepository, VisitRepository>();
builder.Services.AddScoped<IDiagnosisRepository, DiagnosisRepository>();
builder.Services.AddScoped<IPrescriptionItemRepository, PrescriptionItemRepository>();
builder.Services.AddScoped<IPersonRepository, PersonRepository>();
builder.Services.AddScoped<IWorkingDayRepository, WorkingDayRepository>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<IProfileImageStore, ProfileImageStore>();

builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = context =>
        context.ProblemDetails.Extensions["traceId"] =
            Activity.Current?.Id ?? context.HttpContext.TraceIdentifier);
// ✅ NEW
// ===============================
// 2.5) Rate Limiting (auth endpoints)
// ===============================
builder.Services.AddRateLimiter(options =>
{
    // Always return 429 when blocked
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Every endpoint, on top of any named policy it also carries. Keyed by user
    // where there is one, because the risk is a signed-in account looping an
    // export, not an anonymous flood. Anonymous callers fall back to the IP.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var caller = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: caller,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });

    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString(NumberFormatInfo.InvariantInfo);
        }

        var problemDetailsService = context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
        var logger = context.HttpContext.RequestServices
        .GetRequiredService<ILoggerFactory>()
        .CreateLogger("Clinic.RateLimiting");

        logger.LogWarning("Rate limit hit for {Path} from {RemoteIp}",
            context.HttpContext.Request.Path,
            context.HttpContext.Connection.RemoteIpAddress);

        await problemDetailsService.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context.HttpContext,
            ProblemDetails =
            {
                Status = StatusCodes.Status429TooManyRequests,
                Type = "https://tools.ietf.org/html/rfc6585#section-4",
                Title = "Too Many Requests",
                Detail = "Too many attempts. Please try again later."
            }
        });
    };

    // Every profile picture write, whoever makes it. The global limiter counts
    // these too, but 300 requests a minute is a lot of files to write and delete.
    // The routes are all signed in, so the bucket is the account.
    options.AddPolicy("ImageLimiter", httpContext =>
    {
        var caller = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: caller,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });

    // One bucket per caller per action, named "<ip>:<action>", e.g. "127.0.0.1:login".
    // Separate buckets matter: without them, five bad passwords also block the
    // refresh and logout calls, which signs the user out for getting a password wrong.
    options.AddPolicy("AuthLimiter", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        // last path segment names the action: /api/Auth/login -> "login"
        var path = httpContext.Request.Path.Value ?? "";
        var action = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (action.Length == 0)
            action = "auth";

        var permitLimit = action switch
        {
            "login" => 5,       // the brute-force target, keep it tight
            "register" => 10,   // Admin only, but cheap to guard
            _ => 30             // refresh and logout are routine, not attacks
        };

        // The limit must vary only by something already in the key: the factory
        // runs once per new key and its options are cached against that key.
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"{ip}:{action}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });
});

builder.Services.AddControllers();

// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "Bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter: Bearer {your JWT token}"
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[] {}
        }
    });

    var order = new Dictionary<string, int>
    {
        ["Auth"] = 1,
        ["Profile"] = 2,
        ["Users"] = 3,
        ["Audit"] = 4,
        ["People"] = 5,
        ["Doctors"] = 6,
        ["Patients"] = 7,
        ["WorkingDays"] = 8,
        ["Leaves"] = 9,
        ["Appointments"] = 10,
        ["Visits"] = 11,
        ["Diagnoses"] = 12,
        ["Prescriptions"] = 13,
        ["Medicines"] = 14,
        ["Stats"] = 15,
    };

    options.OrderActionsBy(api =>
    {
        var controller = api.ActionDescriptor.RouteValues["controller"];
        return $"{order.GetValueOrDefault(controller!, 999):000}_{controller}";
    });
});

var app = builder.Build();

app.UseExceptionHandler();

// ===============================
// 4) Middleware Pipeline
// ===============================
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

app.UseStaticFiles();

app.UseCors("ClinicApiCorsPolicy");

app.UseAuthentication();
app.UseAuthorization();

app.UseRateLimiter();

app.MapControllers();

app.MapFallbackToFile("index.html");

app.Run();