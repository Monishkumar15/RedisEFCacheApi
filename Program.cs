using System.Text;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using RedisEFCacheApi.Data;
using RedisEFCacheApi.Middleware;
using RedisEFCacheApi.Repositories;
using RedisEFCacheApi.Services;
using Serilog;
using StackExchange.Redis;

// ─────────────────────────────────────────────────────────────
// 1. Bootstrap Serilog before the host starts
//    so any startup errors are also captured in the log
// ─────────────────────────────────────────────────────────────
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(new ConfigurationBuilder()
        .AddJsonFile("appsettings.json")
        .Build())
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting RedisEFCacheApi...");

    var builder = WebApplication.CreateBuilder(args);

    // Replace the default ASP.NET logger with Serilog
    builder.Host.UseSerilog((context, services, configuration) =>
        configuration.ReadFrom.Configuration(context.Configuration)
                     .ReadFrom.Services(services));

    // ─────────────────────────────────────────────────────────
    // 2. Redis — Singleton: one connection pool for the whole app
    //    Used by ProductService for the L1 distributed cache
    // ─────────────────────────────────────────────────────────
    var redisConnectionString = builder.Configuration["Redis:ConnectionString"]!;
    var redisOptions = ConfigurationOptions.Parse(redisConnectionString);
    redisOptions.AbortOnConnectFail = false; // app starts even if Redis is down; reconnects automatically
    builder.Services.AddSingleton<IConnectionMultiplexer>(
        ConnectionMultiplexer.Connect(redisOptions));

    // ─────────────────────────────────────────────────────────
    // 3. EF Core Second-Level Cache (L2) — in-memory per server
    //    Caches EF query results automatically via .Cacheable()
    //    L1 (Redis) = distributed, survives restarts
    //    L2 (Memory) = fast, per-server, cleared on app restart
    // ─────────────────────────────────────────────────────────
    builder.Services.AddMemoryCache();
    builder.Services.AddEFSecondLevelCache(options =>
        options.UseCustomCacheProvider<MemoryCacheServiceProvider>()
               .UseCacheKeyPrefix("EFL2:"));

    // ─────────────────────────────────────────────────────────
    // 4. EF Core DbContext — Scoped: one per HTTP request
    //    The SecondLevelCacheInterceptor is resolved from DI
    //    and added here — NOT inside AppDbContext.OnConfiguring
    // ─────────────────────────────────────────────────────────
    builder.Services.AddDbContext<AppDbContext>((serviceProvider, options) =>
    {
        options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection"));
        options.AddInterceptors(serviceProvider.GetRequiredService<SecondLevelCacheInterceptor>());
    });

    // ─────────────────────────────────────────────────────────
    // 5. JWT Authentication
    //    AddAuthentication sets the default scheme
    //    AddJwtBearer configures how tokens are validated
    // ─────────────────────────────────────────────────────────
    var jwtSettings = builder.Configuration.GetSection("JwtSettings");
    var secretKey = jwtSettings["SecretKey"]!;

    builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer           = true,
            ValidateAudience         = true,
            ValidateLifetime         = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer              = jwtSettings["Issuer"],
            ValidAudience            = jwtSettings["Audience"],
            IssuerSigningKey         = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey))
        };
    });

    builder.Services.AddAuthorization();

    // ─────────────────────────────────────────────────────────
    // 6. Application services — Scoped: one per HTTP request
    // ─────────────────────────────────────────────────────────
    builder.Services.AddScoped<IProductRepository, ProductRepository>();
    builder.Services.AddScoped<IProductService, ProductService>();
    builder.Services.AddScoped<IAuthService, AuthService>();

    // ─────────────────────────────────────────────────────────
    // 7. Controllers + Swagger with JWT Bearer support
    // ─────────────────────────────────────────────────────────
    builder.Services.AddControllers();
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new OpenApiInfo
        {
            Title       = "Redis & EF Second-Level Cache API",
            Version     = "v1",
            Description = "Demonstrates Redis cache-aside (L1) and EF Second-Level Cache (L2) with JWT auth."
        });

        // Declare that this API uses Bearer tokens
        var securityScheme = new OpenApiSecurityScheme
        {
            Name         = "Authorization",
            Type         = SecuritySchemeType.Http,
            Scheme       = "bearer",
            BearerFormat = "JWT",
            In           = ParameterLocation.Header,
            Description  = "Paste your JWT token here. Example: eyJhbGci..."
        };
        options.AddSecurityDefinition("Bearer", securityScheme);

        // Swashbuckle 10.x passes the OpenApiDocument into the factory so the
        // reference can be resolved against the same document that holds the scheme
        options.AddSecurityRequirement(doc => new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecuritySchemeReference("Bearer", doc),
                new List<string>()
            }
        });
    });

    // ─────────────────────────────────────────────────────────
    // 8. Build the app
    // ─────────────────────────────────────────────────────────
    var app = builder.Build();

    // ─────────────────────────────────────────────────────────
    // 9. Middleware pipeline — ORDER MATTERS
    //
    //    ExceptionMiddleware   ← first: wraps everything below
    //    UseHttpsRedirection   ← redirect before auth
    //    UseAuthentication     ← reads + validates the JWT
    //    UseAuthorization      ← checks [Authorize] attributes
    //    MapControllers        ← routes to the correct action
    // ─────────────────────────────────────────────────────────
    app.UseMiddleware<ExceptionMiddleware>();
    app.UseHttpsRedirection();
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "RedisEFCacheApi v1"));
    app.UseAuthentication();
    app.UseAuthorization();
    app.MapControllers();

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application failed to start.");
}
finally
{
    Log.CloseAndFlush();
}
