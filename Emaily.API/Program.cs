using Emaily.API.Authorization;
using Emaily.API.Extensions;
using Emaily.API.Filters;
using Emaily.API.Middlewares;
using Emaily.BLL;
using Emaily.BLL.Helpers;
using Emaily.BLL.Helpers.Interfaces;
using Hangfire;
using Hangfire.Dashboard.BasicAuthorization;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.MicrosoftAccount;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Mail;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using static Emaily.DAL.Entities.BanDetail;

if (File.Exists(".env"))
{
    DotNetEnv.Env.Load();
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddCors(options =>
{
    // First policy: Allow specific origins (for frontend)
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins("https://emaily-plus.vercel.app")
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });

    // Second policy: Allow all origins (for 'submit' endpoint)
    options.AddPolicy("AllowAllOrigins", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod();
        // ملاحظة: لا يمكن استخدام AllowCredentials() مع AllowAnyOrigin() لدواعي أمنية
    });

    // Third policy: Allow localhost origin in Development
    options.AddPolicy("AllowFrontendInDevelopment", policy =>
    {
        policy.WithOrigins("http://127.0.0.1:5500")
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.ContentType = "application/json";
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            context.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString();
        await context.HttpContext.Response.WriteAsync("{\"error\": \"Too many requests. Please try again later.\"}", token);
    };

    options.AddPolicy("forOAuth", httpContext =>
        RateLimitPartition.GetSlidingWindowLimiter(httpContext.GetClientIpAddress(), _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 15,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 4,
            QueueLimit = 0
        }));
    options.AddPolicy("forSupport", httpContext =>
    {
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.GetClientIpAddress(),
            factory: partition => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0
            });
    });
    options.AddPolicy("forSubmit", httpContext =>
    {
        var key = httpContext.Request.RouteValues["PublicApiKey"]?.ToString() ?? "no-key";
        return RateLimitPartition.GetSlidingWindowLimiter($"{key}|{httpContext.GetClientIpAddress()}", _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 4,
            QueueLimit = 0
        });
    });
    options.AddPolicy("perUser", httpContext =>
    {
        var userId = httpContext.User.GetUserIdString();
        var PartitionKey = !string.IsNullOrEmpty(userId) ? userId : httpContext.GetClientIpAddress();

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: PartitionKey,
            factory: partition => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 2 // السماح بوضع طلبين في الطابور لو تعدى الحد لحظياً
            });
    });
    options.AddPolicy("perUserWrite", httpContext =>
    {
        var userId = httpContext.User.GetUserIdString();
        return RateLimitPartition.GetSlidingWindowLimiter(userId, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueLimit = 0
        });
    });
});

var secretKey = Environment.GetEnvironmentVariable("JWT_SECRET_KEY") ?? throw new Exception("JWT Secret Key is missing");

var googleClientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID") ?? throw new Exception("Google Client ID is missing");
var googleClientSecret = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET") ?? throw new Exception("Google Client Secret is missing");

var microsoftClientId = Environment.GetEnvironmentVariable("MICROSOFT_CLIENT_ID") ?? throw new Exception("Microsoft Client ID is missing");
var microsoftClientSecret = Environment.GetEnvironmentVariable("MICROSOFT_CLIENT_SECRET") ?? throw new Exception("Microsoft Client Secret is missing");

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
        ValidateIssuer = true,
        ValidIssuer = Environment.GetEnvironmentVariable("JWT_ISSUER"),
        ValidateAudience = true,
        ValidAudience = Environment.GetEnvironmentVariable("JWT_AUDIENCE"),
        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero
    };
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];

            // لو المسار هو الخاص بالـ OAuth وفيه توكن في الرابط، استخدمه
            if (!string.IsNullOrEmpty(accessToken) &&
                context.HttpContext.Request.Path.StartsWithSegments("/api/oauth")) // عدل المسار حسب الـ API بتاعك
            {
                context.Token = accessToken;
            }
            return Task.CompletedTask;
        },
        OnTokenValidated = context =>
        {
            if (context.SecurityToken is JwtSecurityToken accessToken)
            {
                var purposeClaim = context.Principal?.Claims.FirstOrDefault(c => c.Type == "purpose")?.Value;

                if (string.IsNullOrEmpty(purposeClaim) || purposeClaim != "login")
                {
                    context.Fail("Unauthorized token purpose. This token is not valid for authentication.");
                }

                var cache = context.HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
                if (cache.TryGetValue($"blacklist:{accessToken.RawData}", out _))
                {
                    context.Fail("This token has been revoked (Logged out).");
                }
            }
            return Task.CompletedTask;
        }
    };
})
.AddCookie("ExternalCookie")
.AddGoogle(options =>
{
    options.ClientId = googleClientId;
    options.ClientSecret = googleClientSecret;
    options.SaveTokens = true;

    // 1. مسح الصلاحيات الافتراضية (التي تطلب بيانات الملف الشخصي) إذا لم تكن بحاجة إليها إطلاقاً
    // options.Scope.Clear(); 

    // 2. إضافة صلاحية إرسال الإيميلات فقط عبر Gmail API
    options.Scope.Add("https://www.googleapis.com/auth/gmail.send");
    //options.Scope.Add("https://mail.google.com/");

    options.AccessType = "offline"; // هذه الخاصية الصحيحة لطلب الـ Refresh Token

    options.SignInScheme = "ExternalCookie";

    options.Events.OnRedirectToAuthorizationEndpoint = context =>
    {
        // إضافة prompt=consent لضمان إرجاع الـ Refresh Token في كل مرة (حتى لو اليوزر سجل دخول قبل كده)
        context.Response.Redirect(context.RedirectUri + "&prompt=consent");
        return Task.CompletedTask;
    };
})
.AddMicrosoftAccount(options =>
{
    options.ClientId = microsoftClientId;
    options.ClientSecret = microsoftClientSecret;
    options.SaveTokens = true;

    // 1. إضافة صلاحية إرسال الإيميلات فقط عبر Microsoft Graph API
    options.Scope.Add("Mail.Send");

    // 2. طلب صلاحية الحصول على Refresh Token
    options.Scope.Add("offline_access");

    options.SignInScheme = "ExternalCookie";
});

builder.Services.AddScoped<IAuthorizationHandler, ProjectOwnerHandler>();
builder.Services.AddScoped<CheckProjectOwnershipFilter>();
builder.Services.AddScoped<IAuthorizationHandler, ServiceOwnerHandler>();
builder.Services.AddScoped<CheckServiceOwnershipFilter>();
builder.Services.AddScoped<IAuthorizationHandler, TemplateOwnerHandler>();
builder.Services.AddScoped<CheckTemplateOwnershipFilter>();
builder.Services.AddScoped<IAuthorizationHandler, IntegrationOwnerHandler>();
builder.Services.AddScoped<CheckIntegrationOwnershipFilter>();
builder.Services.AddScoped<IAuthorizationHandler, SubmissionOwnerHandler>();
builder.Services.AddScoped<CheckSubmissionOwnershipFilter>();
builder.Services.AddScoped<IAuthorizationHandler, AttachmentOwnerHandler>();
builder.Services.AddScoped<CheckAttachmentOwnershipFilter>();

builder.Services.AddScoped<InternalMasterApiKeyFilter>();

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("IsProjectOwner", policy =>
        policy.Requirements.Add(new ProjectOwnerRequirement()))
    .AddPolicy("IsServiceOwner", policy =>
        policy.Requirements.Add(new ServiceOwnerRequirement()))
    .AddPolicy("IsTemplateOwner", policy =>
        policy.Requirements.Add(new TemplateOwnerRequirement()))
    .AddPolicy("IsIntegrationOwner", policy =>
        policy.Requirements.Add(new IntegrationOwnerRequirement()))
    .AddPolicy("IsSubmissionOwner", policy =>
        policy.Requirements.Add(new SubmissionOwnerRequirement()))
    .AddPolicy("IsAttachmentOwner", policy =>
        policy.Requirements.Add(new AttachmentOwnerRequirement()));

builder.Services.AddBusinessLogicLayer(builder.Configuration);

// API (JSON Payload)
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
});

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Azure App Service proxies are not on a fixed list. Clear the defaults so the header is accepted.
    // Safe here because the app is only reachable through Azure's front end.
    o.KnownNetworks.Clear();
    o.KnownProxies.Clear();
    o.ForwardLimit = 1;
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();

string? hangfireLogin = builder.Configuration["HANGFIRE_LOGIN"];
string? hangfirePassword = builder.Configuration["HANGFIRE_PASSWORD"];

if (string.IsNullOrEmpty(hangfireLogin) || string.IsNullOrEmpty(hangfirePassword))
{
    throw new Exception("Hangfire login credentials are missing in configuration.");
}


bool isDevelopment = app.Environment.IsDevelopment();

app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    // إعداد فلتر الحماية
    Authorization =
    [
        new BasicAuthAuthorizationFilter(new BasicAuthAuthorizationFilterOptions
        {
            RequireSsl = !isDevelopment, // يُفضل جعلها true عند الرفع على السيرفر إذا كان لديك شهادة SSL (HTTPS)
            SslRedirect = !isDevelopment,
            LoginCaseSensitive = true,
            Users =
            [
                new BasicAuthAuthorizationUser
                {
                    Login = hangfireLogin,
                    PasswordClear = hangfirePassword
                }
            ]
        })
    ]
});
RecurringJob.AddOrUpdate<SubscriptionMonitorHelper>("subscription-monitor", x => x.ExecuteAsync(), "0 6 * * *"); // Every day at 6 AM UTC

if (isDevelopment)
{
    app.UseCors("AllowFrontendInDevelopment");
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    app.UseHsts();
    app.UseCors("AllowFrontend");
}

app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers.Remove("X-Powered-By");
    await next();
});

app.UseHttpsRedirection();

app.UseMiddleware<ForbiddenMiddleware>();

app.UseAuthentication();

app.UseMiddleware<BanCheckMiddleware>();

app.UseRateLimiter();

app.UseAuthorization();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapControllers();
app.Run();