// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;
using Richasy.CalligraphyCatelog.Core;
using Richasy.CalligraphyCatelog.Server;
using System.Globalization;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddOptions<CatalogOptions>()
    .Bind(builder.Configuration.GetSection(CatalogOptions.SectionName));

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, CatalogJsonContext.Default);
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("ReadOnlyPublic", policy =>
    {
        policy.AllowAnyOrigin()
            .WithMethods("GET", "HEAD", "OPTIONS")
            .AllowAnyHeader()
            .WithExposedHeaders("ETag", "Cache-Control", "X-Snapshot-Version");
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        await HttpCaching.WriteJsonAsync(
            context.HttpContext,
            StatusCodes.Status429TooManyRequests,
            new ApiErrorResponse("rate_limit_exceeded", "Too many requests. Please slow down and leverage ETag caching."),
            CatalogJsonContext.Default.ApiErrorResponse).ConfigureAwait(false);
    };

    options.AddPolicy("public-read", httpContext =>
    {
        var catalogOptions = httpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<CatalogOptions>>().Value;
        var permitLimit = Math.Max(1, catalogOptions.RateLimitPermitLimit);
        var windowSeconds = Math.Max(1, catalogOptions.RateLimitWindowSeconds);
        var partitionKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromSeconds(windowSeconds),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true,
            });
    });
});

builder.Services.AddCalligraphyCatalogCore();

var app = builder.Build();

app.UseCors("ReadOnlyPublic");
app.UseRateLimiter();

app.MapCatalogEndpoints();

await app.RunAsync().ConfigureAwait(false);

public partial class Program;
