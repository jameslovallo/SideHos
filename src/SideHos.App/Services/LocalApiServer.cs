using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SideHos.Core.Models;
using SideHos.Core.Proxy;
using SideHos.Core.Validation;

namespace SideHos.App.Services;

/// <summary>
/// Loopback-only bridge between the Firefox extension and SideHos.
/// Exposes a small JSON API and an authenticated reverse proxy for media.
/// </summary>
public sealed class LocalApiServer : IDisposable
{
    public const int DefaultPort = 47831;
    public const int PortAttempts = 5;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly WebApplication _app;
    private readonly ProxyHolder _proxyHolder;
    private bool _disposed;

    private LocalApiServer(WebApplication app, int port, ProxyHolder proxyHolder)
    {
        _app = app;
        Port = port;
        BaseUrl = $"http://127.0.0.1:{port}";
        _proxyHolder = proxyHolder;
    }

    public int Port { get; }
    public string BaseUrl { get; }

    /// <summary>
    /// Supplies the stream proxy after the bridge port is known, so proxy URLs
    /// always point at the port that was actually bound.
    /// </summary>
    public void AttachProxy(StreamProxy proxy) => _proxyHolder.Instance = proxy;

    public static async Task<LocalApiServer> StartAsync(
        StreamSessionRegistry registry,
        Func<AddVideosRequest, Task<AddVideosResponse>> addVideos,
        Func<IReadOnlyList<VideoInfoDto>> getVideos,
        Func<PanelSizeDto>? getPanelSize = null,
        int startPort = DefaultPort,
        int attempts = PortAttempts,
        CancellationToken cancellationToken = default)
    {
        Exception? lastError = null;

        for (var offset = 0; offset < attempts; offset++)
        {
            var port = startPort + offset;
            try
            {
                return await StartOnPortAsync(port, registry, addVideos, getVideos, getPanelSize, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                // Address already in use: try the next port.
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            $"SideHos could not open a local bridge port between {startPort} and {startPort + attempts - 1}.",
            lastError);
    }

    private static async Task<LocalApiServer> StartOnPortAsync(
        int port,
        StreamSessionRegistry registry,
        Func<AddVideosRequest, Task<AddVideosResponse>> addVideos,
        Func<IReadOnlyList<VideoInfoDto>> getVideos,
        Func<PanelSizeDto>? getPanelSize,
        CancellationToken cancellationToken)
    {
        var proxyHolder = new ProxyHolder();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(LocalApiServer).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 1024 * 1024;
        });

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? string.Empty;

            if (rawTarget.StartsWith(ProxyUrlBuilder.Prefix, StringComparison.Ordinal))
            {
                await HandleProxyRequestAsync(context, rawTarget, registry, proxyHolder).ConfigureAwait(false);
                return;
            }

            if (!ApplyApiCors(context))
            {
                return;
            }

            await next().ConfigureAwait(false);
        });

        app.MapGet("/api/health", (HttpContext _) =>
            Results.Json(new HealthDto { Port = port, Version = AppVersion() }, JsonOptions));

        app.MapGet("/api/videos", () =>
            Results.Json(getVideos(), JsonOptions));

        app.MapGet("/api/panel-size", () =>
            Results.Json(getPanelSize?.Invoke() ?? new PanelSizeDto(), JsonOptions));

        app.MapPost("/api/videos", async (HttpContext context) =>
        {
            AddVideosRequest? request;
            try
            {
                request = await JsonSerializer
                    .DeserializeAsync<AddVideosRequest>(context.Request.Body, JsonOptions, context.RequestAborted)
                    .ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return ErrorResult(400, "The request body is not valid JSON.");
            }

            var batchError = VideoRequestValidator.ValidateBatch(request);
            if (batchError is not null)
            {
                return ErrorResult(400, batchError);
            }

            try
            {
                var response = await addVideos(request!).ConfigureAwait(false);
                return Results.Json(response, JsonOptions);
            }
            catch (Exception ex)
            {
                return ErrorResult(500, $"SideHos could not add the videos. {ex.Message}");
            }
        });

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new LocalApiServer(app, port, proxyHolder);
    }

    private static IResult ErrorResult(int statusCode, string message)
        => Results.Json(new { error = message }, JsonOptions, statusCode: statusCode);

    private static string AppVersion()
    {
        var version = typeof(LocalApiServer).Assembly.GetName().Version;
        return version is null ? "1.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    /// <summary>
    /// Allows only extension pages (moz-extension://) to call the JSON API.
    /// Non-browser clients such as curl send no Origin and are allowed through.
    /// </summary>
    private static bool ApplyApiCors(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        if (!origin.StartsWith("moz-extension://", StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.WriteAsync("{\"error\":\"Origin not allowed.\"}").GetAwaiter().GetResult();
            return false;
        }

        context.Response.Headers["Access-Control-Allow-Origin"] = origin;
        context.Response.Headers["Vary"] = "Origin";
        context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        context.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
        context.Response.Headers["Access-Control-Max-Age"] = "600";

        if (string.Equals(context.Request.Headers["Access-Control-Request-Private-Network"], "true", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
        }

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return false;
        }

        return true;
    }

    private static async Task HandleProxyRequestAsync(
        HttpContext context,
        string rawTarget,
        StreamSessionRegistry registry,
        ProxyHolder proxyHolder)
    {
        // Real browsers attach Origin to media requests. LibVLC does not, so this keeps
        // arbitrary web pages from using the loopback proxy even if a token leaked.
        if (!string.IsNullOrEmpty(context.Request.Headers.Origin.ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (proxyHolder.Instance is not { } proxy)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        HttpMethod? method = HttpMethods.IsGet(context.Request.Method) ? HttpMethod.Get
            : HttpMethods.IsHead(context.Request.Method) ? HttpMethod.Head
            : null;
        if (method is null)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (!ProxyUrlBuilder.TryParseRequestTarget(rawTarget, out var token, out var targetUri) ||
            !registry.TryGet(token, out var session))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var range = context.Request.Headers.Range.Count > 0 ? context.Request.Headers.Range.ToString() : null;

        try
        {
            using var upstream = await proxy
                .FetchAsync(session, targetUri, range, method, context.RequestAborted)
                .ConfigureAwait(false);

            var response = context.Response;
            response.StatusCode = upstream.StatusCode;

            if (!string.IsNullOrEmpty(upstream.ContentType))
            {
                response.ContentType = upstream.ContentType;
            }

            foreach (var (name, value) in upstream.Headers)
            {
                response.Headers[name] = value;
            }

            if (upstream.ContentLength is { } length)
            {
                response.ContentLength = length;
            }

            if (method != HttpMethod.Head && upstream.Body is not null)
            {
                await upstream.Body.CopyToAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The player closed the connection or the app is shutting down.
        }
        catch (Exception)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }

    private sealed class ProxyHolder
    {
        public StreamProxy? Instance { get; set; }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _app.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // The app is exiting; nothing useful can be done here.
        }

        try
        {
            _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Ignore disposal races during shutdown.
        }
    }
}
