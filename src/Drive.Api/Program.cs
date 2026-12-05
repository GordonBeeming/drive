using Drive.Api.Auth;
using Drive.Api.Data;
using Drive.Api.Endpoints;
using Drive.Api.Infrastructure;
using Drive.Api.Storage;
using Drive.Contracts;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Authorization;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.Configure<DriveOptions>(builder.Configuration.GetSection(DriveOptions.SectionName));

// Every route, including chunk uploads, stays under the request cap; the API rejects anything larger
// before reading it so one oversized upload cannot tie up a connection. Routes that need more say so.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = DriveLimits.RequestMaxBytes);

// DTOs serialise through the shared source-generated context so the API and the AOT client agree byte for byte.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, DriveJsonContext.Default));

builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddDriveDatabase(retryOnFailure: true, commandTimeoutSeconds: 60);

builder.Services.AddDriveIdentity();
builder.Services.AddSingleton<JwtKeys>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<MountAccess>();
builder.Services.AddScoped<MountWork>();
builder.Services.AddScoped<LeaseService>();
builder.Services.AddSingleton<ChangeSignal>();
builder.Services.AddSingleton<LongPollGate>();

builder.Services.AddBlobChunkStore();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<JwtKeys, IOptions<DriveOptions>, TimeProvider>((jwt, keys, drive, clock) =>
    {
        jwt.MapInboundClaims = false;
        jwt.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = drive.Value.Auth.Issuer,
            ValidAudience = drive.Value.Auth.Audience,
            IssuerSigningKeys = keys.ValidationKeys,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            // Lifetime follows the app's clock, the same one that stamps issued tokens, so the two cannot disagree.
            LifetimeValidator = (notBefore, expires, _, parameters) =>
            {
                var now = clock.GetUtcNow().UtcDateTime;
                return expires is not null
                    && expires.Value + parameters.ClockSkew >= now
                    && (notBefore is null || notBefore.Value - parameters.ClockSkew <= now);
            },
            NameClaimType = "sub",
            RoleClaimType = "role",
        };
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AuthEndpoints.AdminPolicy, policy => policy.RequireRole(Caller.AdminRole));
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, ProblemAuthorizationHandler>();
builder.Services.AddSingleton<RefreshThrottle>();
builder.Services.AddDriveRateLimiting();

var app = builder.Build();

// A missing setting should stop the process at start with its name, not fail the first request that needs it.
StartupChecks.Validate(app.Configuration, app.Environment);
foreach (var key in StartupChecks.MissingRecommended(app.Configuration))
{
    app.Logger.LogWarning("The setting {Key} is not set. Without a previous signing key, rotating the signing key signs every device out at once.", key);
}

// A short signing key is refused here too.
_ = app.Services.GetRequiredService<JwtKeys>();

app.UseMiddleware<ProblemMiddleware>();
app.UseRouting();
app.UseMiddleware<ClientVersionMiddleware>();
app.UseAuthentication();
app.UseRateLimiter();
app.UseMiddleware<RequestScopeMiddleware>();
app.UseAuthorization();

app.MapDefaultEndpoints();

app.MapAnonymous();

var account = app.MapGroup(string.Empty).RequireAuthorization();
account.MapAccount();

var deviceBound = app.MapGroup(string.Empty).RequireAuthorization().RequireDevice();
deviceBound.MapMounts();
deviceBound.MapNodes();
deviceBound.MapLeases();
deviceBound.MapUploads();
deviceBound.MapBatches();
deviceBound.MapSync();

app.Run();

/// <summary>Entry point marker so integration tests can host the API in memory.</summary>
public partial class Program;
