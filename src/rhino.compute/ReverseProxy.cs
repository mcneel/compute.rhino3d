using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Compute.Http;
using compute.geometry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Serilog;

namespace rhino.compute
{
    public class ReverseProxyModule
    {
        static int initCalled = 0;
        static Task initTask;
        static HttpClient client;
        private const string API_KEY_HEADER = "RhinoComputeKey";
        public const string METADATA_HEADER = "Rhino-Compute-Metadata";
        // HttpContext.Items keys for the client's request encoding and its CountingReadStream, set before compression unpacks it.
        public static readonly object REQUEST_ENCODING = new object();
        public static readonly object REQUEST_RECEIVED = new object();

        // On once a child's /healthcheck says its usage log is on, which it is while Rhino's usage meter meters it: the
        // children then write usage records. Until then nothing here takes part in usage logging.
        public static volatile bool UsageLog;

        static void Initialize()
        {
            // Use an atomic compare-and-swap so that concurrent first requests cannot
            // both pass this guard and double-initialize the HttpClient or child processes.
            if (System.Threading.Interlocked.CompareExchange(ref initCalled, 1, 0) != 0)
                return;

            Log.Debug($"Initializing reverse proxy at {DateTime.Now.ToLocalTime()}");

            // SocketsHttpHandler gives direct control over connection pool lifetime.
            // PooledConnectionIdleTimeout ensures we close idle connections to compute.geometry
            // before it closes them on its end, avoiding SocketExceptions in the pool scavenger.
            client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60)
            });
            client.DefaultRequestHeaders.Add("User-Agent", $"compute.rhino3d-proxy/1.0.0");
            client.Timeout = TimeSpan.FromSeconds(Config.ReverseProxyRequestTimeout);

            // Launch child processes on start. Getting the base url is enough to get things rolling
            if (ComputeChildren.SpawnOnStartup)
            {
                InitializeChildren();
            }
        }

        static void InitializeChildren()
        {
            ComputeChildren.UpdateLastCall();
            initTask = Task.Run(() =>
            {
                var (url, port) = ComputeChildren.GetComputeServerBaseUrl();
                ComputeChildren.MoveToFrontOfQueue(port);
            });
        }

        static System.Timers.Timer concurrentRequestLogger;
        static int activeConcurrentRequests;
        static int maxConcurrentRequests;
        class ConcurrentRequestTracker : System.IDisposable
        {
            public ConcurrentRequestTracker()
            {
                activeConcurrentRequests++;
                if (activeConcurrentRequests > maxConcurrentRequests)
                    maxConcurrentRequests = activeConcurrentRequests;
            }

            public void Dispose()
            {
                activeConcurrentRequests--;
            }
        }
        public static void InitializeConcurrentRequestLogging(Microsoft.Extensions.Logging.ILogger logger)
        {
            // log once per minute
            var span = new System.TimeSpan(0, 1, 0);
            concurrentRequestLogger = new System.Timers.Timer(span.TotalMilliseconds);
            concurrentRequestLogger.Elapsed += (s, e) =>
            {
                logger.LogInformation($"Max concurrent requests = {maxConcurrentRequests}");
                maxConcurrentRequests = activeConcurrentRequests;
            };
            concurrentRequestLogger.AutoReset = true;
            concurrentRequestLogger.Start();
        }

        public static void MapEndpoints(IEndpointRouteBuilder app)
        {
            Initialize();

            app.MapGet("/robots.txt", async (context) => await context.Response.WriteAsync("User-agent: *\nDisallow: / "));
            app.MapGet("/idlespan", async (context) => { Serilog.Log.Debug($"Request received to /idlespan endpoint"); await context.Response.WriteAsync($"{ComputeChildren.IdleSpan()}"); });
            app.MapGet("/", (context) =>
            {
                InitializeChildren();
                context.Response.Redirect("https://www.rhino3d.com/compute");
                return Task.CompletedTask;
            });
            // /activechildren is the long-standing slug-style endpoint name. /active-children is a
            // kebab-case alias matching the style of the newer /shutdown-children, /recycle-children
            // etc. Both routes share the same handler. The original slug stays for backward compat.
            app.MapGet("/activechildren", ActiveChildrenEndpoint);
            app.MapGet("/active-children", ActiveChildrenEndpoint);
            app.MapGet("/launch", LaunchChildren);
            app.MapGet("/favicon.ico", async (context) => await context.Response.WriteAsync("Handled"));

            // Child-lifecycle management endpoints. All POST so they're auth-gated by the
            // existing ApiKeyMiddleware when RHINO_COMPUTE_KEY is configured. Registered before
            // the catch-all proxy route below so they're not forwarded to a compute.geometry child.
            app.MapPost("/shutdown-children", ShutdownChildrenEndpoint);
            app.MapPost("/recycle-children",  RecycleChildrenEndpoint);
            app.MapPost("/launch-children",   LaunchChildrenEndpoint);
            app.MapPost("/launch-child",      LaunchChildEndpoint);

            // Guard against accidental hits on the internal /shutdown endpoint. Without this,
            // the catch-all proxy below would forward POST /shutdown to one round-robin-selected
            // compute.geometry child, silently killing it (it would respawn on the next
            // /grasshopper request, but the side-effect is surprising). The 400 with a hint
            // points users at the right endpoint instead.
            app.MapPost("/shutdown", async (HttpResponse res) =>
            {
                res.StatusCode = 400;
                await res.WriteAsJsonAsync(new
                {
                    error = "POST /shutdown is internal-only (rhino.compute → compute.geometry). " +
                            "Use POST /shutdown-children to shut down children from outside the cluster."
                });
            });

            // The MCP server: session routing onto pool children. Registered before the
            // catch-all so /mcp is not forwarded verbatim to a round-robin child.
            McpProxyModule.MapEndpoints(app);

            // routes that are proxied to compute.geometry
            app.MapGet("/{*uri}", ReverseProxyGet);
            app.MapPost("/grasshopper", ReverseProxyPost);
            app.MapPost("/{*uri}", ReverseProxyPost);
        }

        // GET /activechildren and GET /active-children — report the number of compute.geometry
        // children READY TO SERVE (port open, in the pool) as a plain integer body. Always 200:
        // this is a query that always succeeds and "0" is a valid answer (no children ready yet),
        // so a 503 would wrongly imply the endpoint itself failed. Callers treat > 0 as ready.
        // Pure report, NO side effects: it never spawns a child, so polling it can never start
        // the metered software charge. To launch children use POST /launch-children (fill to
        // SpawnCount) or POST /launch-child (add one).
        //
        // NOTE: the count is the READY pool (ComputeChildren.CurrentChildCount), not the raw OS
        // process count — a child still loading Rhino is not counted until its port is open.
        static async Task ActiveChildrenEndpoint(HttpContext context)
        {
            await context.Response.WriteAsync($"{ComputeChildren.CurrentChildCount}");
        }

        // POST /shutdown-children — gracefully shut down children. No params = all; ?port=N
        // = just that one. Does not respawn. After shutdown-all, the next /grasshopper request
        // triggers an auto-spawn back to SpawnCount; to confirm the ready count, poll
        // /activechildren (it never spawns).
        static async Task ShutdownChildrenEndpoint(HttpRequest req, HttpResponse res)
        {
            if (!TryParsePortFilter(req, out int? portFilter, out string parseError))
            {
                res.StatusCode = 400;
                await res.WriteAsJsonAsync(new { error = parseError });
                return;
            }
            var (shutdown, _) = ComputeChildren.ShutdownChildren("shutdown-children", portFilter, respawn: false);
            await res.WriteAsJsonAsync(new
            {
                shutdown,
                active = ComputeChildren.CurrentChildCount,
            });
        }

        // POST /recycle-children — shut down + respawn. No params = all; ?port=N = just that one.
        // Sequential (waits for each replacement to be serving before moving on) so the queue
        // never drops to zero mid-recycle when other children are handling traffic.
        static async Task RecycleChildrenEndpoint(HttpRequest req, HttpResponse res)
        {
            if (!TryParsePortFilter(req, out int? portFilter, out string parseError))
            {
                res.StatusCode = 400;
                await res.WriteAsJsonAsync(new { error = parseError });
                return;
            }
            var (shutdown, spawned) = ComputeChildren.ShutdownChildren("recycle-children", portFilter, respawn: true);
            await res.WriteAsJsonAsync(new
            {
                shutdown,
                spawned,
                active = ComputeChildren.CurrentChildCount,
            });
        }

        // POST /launch-children — fill the pool up to SpawnCount. No-op when already at or above.
        // To raise capacity permanently, restart rhino.compute with a higher --childcount;
        // /launch-children only fills to the configured baseline. Honors LoadChildrenSequentially.
        static async Task LaunchChildrenEndpoint(HttpRequest req, HttpResponse res)
        {
            var spawned = ComputeChildren.LaunchChildren();
            await res.WriteAsJsonAsync(new
            {
                spawned,
                active = ComputeChildren.CurrentChildCount,
            });
        }

        // POST /launch-child — add one child to the pool. Can push above SpawnCount up to the
        // MaxChildren cap. ?port=N requests a specific port; otherwise picks the next free one.
        // 400 = malformed/out-of-range port. 409 = port in use. 503 = at MaxChildren.
        static async Task LaunchChildEndpoint(HttpRequest req, HttpResponse res)
        {
            int? requestedPort = null;
            if (req.Query.TryGetValue("port", out var portValue) && !string.IsNullOrEmpty(portValue))
            {
                if (!int.TryParse(portValue, out int parsed))
                {
                    res.StatusCode = 400;
                    await res.WriteAsJsonAsync(new { error = "Port must be an integer." });
                    return;
                }
                requestedPort = parsed;
            }
            try
            {
                int port = ComputeChildren.LaunchChild(requestedPort);
                await res.WriteAsJsonAsync(new { spawned = new[] { port } });
            }
            catch (ArgumentOutOfRangeException ex)
            {
                res.StatusCode = 400;
                await res.WriteAsJsonAsync(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                // Distinguish "max children reached" (503) from "port in use" or "no port available" (409).
                res.StatusCode = ex.Message.StartsWith("Maximum child count reached") ? 503 : 409;
                await res.WriteAsJsonAsync(new { error = ex.Message });
            }
        }

        // Parses optional ?port=N from the query. Returns false with errorMessage when the
        // value is present but unparseable or out of range. Returns true with portFilter=null
        // when no port parameter was supplied (caller should operate on all children).
        static bool TryParsePortFilter(HttpRequest req, out int? portFilter, out string errorMessage)
        {
            portFilter = null;
            errorMessage = null;
            if (!req.Query.TryGetValue("port", out var portValue) || string.IsNullOrEmpty(portValue))
                return true;
            if (!int.TryParse(portValue, out int parsed))
            {
                errorMessage = "Port must be an integer.";
                return false;
            }
            if (parsed < 6001 || parsed > 65535)
            {
                errorMessage = "Port must be in range 6001-65535.";
                return false;
            }
            portFilter = parsed;
            return true;
        }

        static async Task LaunchChildren(HttpRequest request, HttpResponse response)
        {
            // Reject malformed input cleanly instead of letting Convert.ToInt32 throw a
            // FormatException that would bubble up to the global exception handler.
            if (!int.TryParse(request.Query["children"], out int children) || children <= 0)
            {
                response.StatusCode = 400;
                await response.WriteAsync("children query parameter must be a positive integer");
                return;
            }
            if (!int.TryParse(request.Query["parent"], out int parentProcessId))
            {
                response.StatusCode = 400;
                await response.WriteAsync("parent query parameter must be an integer");
                return;
            }
            if (children > ComputeChildren.MaxChildren)
            {
                Log.Warning("/launch capped from {Requested} to {Cap} children", children, ComputeChildren.MaxChildren);
                children = ComputeChildren.MaxChildren;
            }
            if (Program.IsParentRhinoProcess(parentProcessId))
            {
                for (int i=0; i<children; i++)
                {
                    // Fire-and-forget: spawn children in the background and return immediately,
                    // matching the original non-async behavior. Discard documents the intent
                    // and silences CS4014 now that the enclosing method is async.
                    _ = System.Threading.Tasks.Task.Run(() => ComputeChildren.LaunchCompute());
                }
            }
        }

        internal static async Task AwaitInitTask()
        {
            var task = initTask;
            if (task == null)
                return;
            try
            {
                await task;
            }
            catch (Exception ex)
            {
                // A failed or cancelled startup must not fail every later request; this request
                // goes on to start a child itself.
                Log.Warning("Starting compute.geometry children failed: {Message}", ex.Message);
            }
            finally
            {
                _ = System.Threading.Interlocked.CompareExchange(ref initTask, null, task);
            }
        }

        static async Task<HttpResponseMessage> SendProxyRequest(HttpRequest initialRequest, HttpMethod method, string baseurl, string metadata, string account)
        {
            string proxyUrl = $"{baseurl}{initialRequest.Path}{initialRequest.QueryString}";

            // mark the current time as a call to a compute child process
            ComputeChildren.UpdateLastCall();

            if (method == HttpMethod.Post)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, proxyUrl);

                // Read in full first, so the timeout covers the child's work and not the client's upload.
                var body = new System.IO.MemoryStream((int)Math.Clamp(initialRequest.ContentLength ?? 0, 0, int.MaxValue));
                await initialRequest.Body.CopyToAsync(body, initialRequest.HttpContext.RequestAborted);
                CopyRequestHeaders(initialRequest, req, metadata, account);
                var content = new ByteArrayContent(body.GetBuffer(), 0, (int)body.Length);
                if (!string.IsNullOrWhiteSpace(initialRequest.ContentType) &&
                    System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(initialRequest.ContentType, out var parsedContentType))
                    content.Headers.ContentType = parsedContentType;
                else
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                req.Content = content;
                return await client.SendAsync(req);
            }

            if (method == HttpMethod.Get)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, proxyUrl);
                CopyRequestHeaders(initialRequest, req, metadata, account);
                return await client.SendAsync(req);
            }

            throw new System.NotSupportedException("Only GET and POST are currently supported for reverse proxy");
        }

        static void CopyRequestHeaders(HttpRequest from, HttpRequestMessage to, string metadata, string account)
        {
            if (from.Headers.TryGetValue(API_KEY_HEADER, out var key))
                to.Headers.TryAddWithoutValidation(API_KEY_HEADER, key.ToString());
            AddUsageHeaders(from, to, metadata, account);
        }

        // While the usage log is on, what a child needs for a request's usage record: its metadata, the account it's
        // billed to, and the client's side of it. From is null for a call rhino.compute makes itself.
        internal static void AddUsageHeaders(HttpRequest from, HttpRequestMessage to, string metadata, string account)
        {
            if (!string.IsNullOrEmpty(metadata))
                to.Headers.TryAddWithoutValidation(METADATA_HEADER, metadata);
            if (!string.IsNullOrEmpty(account))
                to.Headers.TryAddWithoutValidation(LocalConnections.ACCOUNT_HEADER, account);
            if (!UsageLog)
                return;
            // The child packs the answer, so the size it records is the size sent; the answer is passed on as is.
            if (from != null && Config.Compression && CompressionMiddleware.AcceptsGzip(from.Headers.AcceptEncoding))
                to.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            string encoding = from?.HttpContext.Items[REQUEST_ENCODING] as string ?? "none";
            long bytes = (from?.HttpContext.Items[REQUEST_RECEIVED] as CountingReadStream)?.BytesRead ?? 0;
            to.Headers.TryAddWithoutValidation(HttpCompression.CLIENT_REQUEST_HEADER, $"encoding={encoding}; bytes={bytes}");
        }

        // The Rhino-Compute-Metadata a request's usage record gets: a nested call carries that of the request it was made
        // for, which its child names in LocalConnections.CALLER_HEADER, else that of the request its child is serving,
        // whatever Rhino-Compute-Metadata it has. Which child opened a connection can't change, so it's looked up once
        // per connection, and only while the usage log is on.
        internal static string Metadata(HttpRequest req)
        {
            if (!UsageLog)
                return null;
            int port = NestedCallPort(req);
            if (port == 0)
                return EscapedJson(req.Headers[METADATA_HEADER].ToString());
            string caller = req.Headers[LocalConnections.CALLER_HEADER].ToString();
            return caller.Length > 0 ? caller : ComputeChildren.MetadataServedBy(port);
        }

        // The account a request's usage record gets. From outside, the Rhino-Compute-Account header, and only when
        // this server is told a front door sets it (Config.TrustAccountHeader): anyone else could name any account.
        // A nested call gets the account of the request it was made for, as this server noted it.
        internal static string Account(HttpRequest req)
        {
            if (!UsageLog)
                return null;
            int port = NestedCallPort(req);
            if (port == 0)
                return Config.TrustAccountHeader ? LocalConnections.AccountId(req.Headers[LocalConnections.ACCOUNT_HEADER].ToString()) : null;
            return ComputeChildren.AccountServedBy(port, LocalConnections.AccountId(req.Headers[LocalConnections.CALLER_ACCOUNT_HEADER].ToString()));
        }

        // The port of the child that made this request as a nested call, or 0.
        static int NestedCallPort(HttpRequest req)
        {
            var connection = req.HttpContext.Connection;
            var items = req.HttpContext.Features.Get<Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature>()?.Items;
            if (items != null && items.TryGetValue(NESTED_CALL_PORT, out object cached))
                return (int)cached;
            int port = ComputeChildren.NestedCallPort(connection.RemoteIpAddress, connection.RemotePort, connection.LocalPort);
            if (items != null)
                items[NESTED_CALL_PORT] = port;
            return port;
        }

        static readonly object NESTED_CALL_PORT = new object();

        // Headers sent to a child must be ASCII, so metadata goes on as JSON with anything else escaped. What isn't JSON
        // is left out, as the child would leave it out of the record.
        static string EscapedJson(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(value);
                return System.Text.Json.JsonSerializer.Serialize(json.RootElement);
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        // GET and POST routes both delegate to the shared handler; the /grasshopper route
        // is intentionally mapped to ReverseProxyPost as it requires no special handling.
        private static async Task ReverseProxyGet(HttpRequest req, HttpResponse res)
            => await ReverseProxyHandler(req, res, HttpMethod.Get);

        private static async Task ReverseProxyPost(HttpRequest req, HttpResponse res)
            => await ReverseProxyHandler(req, res, HttpMethod.Post);

        // Shared proxy handler: forwards the request to a compute.geometry child, propagates
        // the response status code, and promotes the responding child to the front of the queue
        // on success so it is preferred for the next round-robin selection.
        private static async Task ReverseProxyHandler(HttpRequest req, HttpResponse res, HttpMethod method)
        {
            await AwaitInitTask();
            string responseString = null;
            byte[] responseBytes = null;
            try
            {
                using (new ConcurrentRequestTracker())
                {
                    string metadata = Metadata(req);
                    string account = Account(req);
                    using (var child = UsageLog ? ComputeChildren.AcquireChild(metadata, req.Path, account) : ComputeChildren.AcquireChild())
                    using (var proxyResponse = await SendProxyRequest(req, method, child.BaseUrl, metadata, account))
                    {
                        ComputeChildren.UpdateLastCall();
                        if (proxyResponse.StatusCode == System.Net.HttpStatusCode.OK)
                            ComputeChildren.MoveToFrontOfQueue(child.Port);

                        res.StatusCode = (int)proxyResponse.StatusCode;
                        // Forward the upstream Content-Type so JSON responses arrive at the caller
                        // as application/json rather than the ASP.NET Core default text/plain.
                        if (proxyResponse.Content.Headers.ContentType != null)
                            res.ContentType = proxyResponse.Content.Headers.ContentType.ToString();
                        if (!UsageLog)
                            responseString = await proxyResponse.Content.ReadAsStringAsync();
                        else
                        {
                            // Packed by the child when the client takes gzip; compression leaves an encoded answer as it is.
                            if (proxyResponse.Content.Headers.ContentEncoding.Count > 0)
                                res.Headers.ContentEncoding = string.Join(", ", proxyResponse.Content.Headers.ContentEncoding);
                            responseBytes = await proxyResponse.Content.ReadAsByteArrayAsync();
                        }
                    }
                }
                // The child is free once its response is read; a slow client shouldn't hold it.
                if (responseBytes != null)
                    await res.Body.WriteAsync(responseBytes, req.HttpContext.RequestAborted);
                else
                    await res.WriteAsync(responseString);
            }
            catch (Exception ex) when (ex is Microsoft.AspNetCore.Connections.ConnectionResetException ||
                                       ex is OperationCanceledException)
            {
                if (ex is OperationCanceledException && !req.HttpContext.RequestAborted.IsCancellationRequested)
                {
                    // HttpClient timeout (TaskCanceledException extends OperationCanceledException):
                    // the client did not cancel — return 504 so the caller knows the backend didn't respond in time.
                    Log.Warning("{Method} request to compute child timed out: {Path}", method, req.Path);
                    res.StatusCode = StatusCodes.Status504GatewayTimeout;
                    await res.WriteAsync("Gateway timeout: compute child did not respond in time.");
                }
                else
                {
                    Log.Debug("{Method} request cancelled or connection reset by client: {Path}", method, req.Path);
                }
            }
        }
    }
}
