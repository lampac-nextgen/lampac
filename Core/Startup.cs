using Core.Endpoints;
using Core.Middlewares;
using Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Newtonsoft.Json;
using Shared;
using Shared.Models.Base;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Entrys;
using Shared.Models.Module.Interfaces;
using Shared.PlaywrightCore;
using Shared.Services;
using Shared.Services.Hybrid;
using Shared.Services.Pools;
using Shared.Services.Utilities;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Core;

public class Startup
{
    #region Startup
    static readonly object _exceptionLogInitLock = new object();
    static FileStream _exceptionLogFileStream;
    static StreamWriter _exceptionLogWriter;

    static IApplicationBuilder _app = null;

    public static bool IsShutdown { get; private set; }

    public IConfiguration Configuration { get; }

    public static IServiceCollection serviceCollection { get; private set; }

    public static IMemoryCache memoryCache { get; private set; }

    public Startup(IConfiguration configuration)
    {
        Configuration = configuration;
    }
    #endregion

    #region ConfigureServices
    public void ConfigureServices(IServiceCollection services)
    {
        var init = CoreInit.conf;
        SafeHttpUrl.AllowPrivate = () => CoreInit.conf.serverproxy.allow_private;
        var mods = init.BaseModule;

        serviceCollection = services;

        #region IHttpClientFactory - proxy
        services.AddHttpClient("proxy").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = SafeHttpUrl.ConnectAsync,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseCookies = false
        });

        services.AddHttpClient("proxyRedirect").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseCookies = false
        });
        #endregion

        #region IHttpClientFactory - proxyimg
        services.AddHttpClient("proxyimg").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = SafeHttpUrl.ConnectAsync,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseCookies = false
        });

        services.AddHttpClient("http2proxyimg", client =>
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = SafeHttpUrl.ConnectAsync,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
            UseCookies = false
        });
        #endregion

        #region IHttpClientFactory - base
        services.AddHttpClient("base").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseCookies = false
        });

        services.AddHttpClient("baseNoRedirect").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseCookies = false
        });

        // для Http.DownloadFile: адрес берётся из запроса клиента, файл сохраняется на диск
        services.AddHttpClient("safeNoRedirect").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = SafeHttpUrl.ConnectAsync,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseCookies = false
        });
        #endregion

        #region IHttpClientFactory - http2
        services.AddHttpClient("http2", client =>
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
            UseCookies = false
        });

        services.AddHttpClient("http2NoRedirect", client =>
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
            UseCookies = false
        });
        #endregion

        #region IHttpClientFactory - http3
        services.AddHttpClient("http3", client =>
        {
            client.DefaultRequestVersion = HttpVersion.Version30;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
            UseCookies = false
        });

        services.AddHttpClient("http3NoRedirect", client =>
        {
            client.DefaultRequestVersion = HttpVersion.Version30;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
            UseCookies = false
        });
        #endregion

        services.RemoveAll<IHttpMessageHandlerBuilderFilter>();

        services.Configure<CookiePolicyOptions>(options =>
        {
            options.CheckConsentNeeded = context => true;
            options.HttpOnly = Microsoft.AspNetCore.CookiePolicy.HttpOnlyPolicy.Always;
            options.Secure = CookieSecurePolicy.SameAsRequest;
            options.MinimumSameSitePolicy = SameSiteMode.Lax;
        });

        if (init.listen.compression)
        {
            services.AddResponseCompression(options =>
            {
                options.MimeTypes = CoreInit.CompressionMimeTypes;
            });
        }

        if (init.listen.LimitHttpRequests > 0)
        {
            services.AddRateLimiter(options =>
            {
                options.AddConcurrencyLimiter("http-concurrency", limiter =>
                {
                    limiter.PermitLimit = CoreInit.conf.listen.LimitHttpRequests;
                    limiter.QueueLimit = 0;
                });

                options.OnRejected = (context, token) =>
                {
                    context.HttpContext.Response.Headers.RetryAfter = "1";
                    context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return ValueTask.CompletedTask;
                };
            });
        }

        services.AddMemoryCache(o =>
        {
            o.TrackStatistics = CoreInit.conf.openstat.enable;
        });

        services.AddSingleton<IActionDescriptorChangeProvider>(DynamicActionDescriptorChangeProvider.Instance);
        services.AddSingleton(DynamicActionDescriptorChangeProvider.Instance);

        IMvcBuilder mvcBuilder = services.AddControllersWithViews(o => o.Conventions.Add(new InheritedHelpersConvention()));

        mvcBuilder.AddJsonOptions(options =>
        {
            //options.JsonSerializerOptions.IgnoreNullValues = true;
            options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault;
        });

        Shared.Startup.Configure(null, new NativeWebSocket());

        #region load modules
        ModuleRepository.UpdateModules();

        List<string> cacheModuePaths = new(100);
        Directory.CreateDirectory(Path.Combine("cache", "module"));

        var skipCompilationFolders = new HashSet<string>(mods.SkipModules ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (string modfolder in new string[] { "mods", "module" })
        {
            if (Directory.Exists(modfolder))
            {
                #region module references
                string referencesPath = Path.Combine(Environment.CurrentDirectory, modfolder, "references");

                if (Directory.Exists(referencesPath))
                {
                    foreach (string dllFile in Directory.GetFiles(referencesPath, "*.dll", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var loadedAssembly = Assembly.LoadFrom(dllFile);
                            mvcBuilder.AddApplicationPart(loadedAssembly);
                            CSharpEval.appReferences.Add(MetadataReference.CreateFromFile(loadedAssembly.Location));

                            Console.WriteLine($"load reference: {dllFile}");
                        }
                        catch (System.Exception ex)
                        {
                            Console.WriteLine($"Failed to load reference {dllFile}: {ex.Message}");
                            throw new Exception();
                        }
                    }
                }
                #endregion

                #region *.dll
                foreach (string path in Directory.GetFiles(modfolder, "*.dll"))
                {
                    try
                    {
                        var mod = new RootModule
                        {
                            assembly = Assembly.LoadFile(Path.Combine(Environment.CurrentDirectory, path)),
                            name = Path.GetFileName(path),
                            hash = CrypTo.md5File(path)
                        };

                        CoreInit.modules.Add(mod);

                        Console.WriteLine($"load {modfolder}: " + mod.name);
                        mvcBuilder.AddApplicationPart(mod.assembly);
                    }
                    catch (System.Exception ex)
                    {
                        Console.WriteLine(ex.Message + "\n");
                        throw new Exception();
                    }
                }
                #endregion

                #region compilation
                List<string> compilationFolders = new();

                foreach (string folderMod in Directory.GetDirectories(Path.Combine(AppContext.BaseDirectory, modfolder)))
                {
                    if (mods.LoadModules == null || mods.LoadModules.Length == 0)
                        continue;

                    void add(string folder)
                    {
                        string folderName = Path.GetFileName(folder);
                        if (skipCompilationFolders.Contains(folderName))
                        {
                            Console.WriteLine($"skip compilation {modfolder}: {folderName}");
                            return;
                        }

                        if (mods.LoadModules[0] != ".*")
                        {
                            string folderNameMainMod = Path.GetFileName(folderMod);

                            foreach (string lm in mods.LoadModules)
                            {
                                if (lm == folderName || lm == folderNameMainMod)
                                {
                                    compilationFolders.Add(folder);
                                    break;
                                }
                                else if (lm.IndexOfAny(['*', '?', '[']) != -1)
                                {
                                    if (Regex.IsMatch(folderName, lm) || Regex.IsMatch(folderNameMainMod, lm))
                                    {
                                        compilationFolders.Add(folder);
                                        break;
                                    }
                                }
                            }
                        }
                        else
                        {
                            compilationFolders.Add(folder);
                        }
                    }

                    if (File.Exists(Path.Combine(folderMod, "manifest.json")))
                    {
                        add(folderMod);
                    }
                    else
                    {
                        string folderName = Path.GetFileName(folderMod);
                        if (skipCompilationFolders.Contains(folderName))
                        {
                            Console.WriteLine($"skip compilation {modfolder}: {folderName}");
                            continue;
                        }

                        foreach (string recurseMod in Directory.GetDirectories(folderMod))
                        {
                            string manifest = Path.Combine(recurseMod, "manifest.json");
                            if (File.Exists(manifest))
                                add(recurseMod);
                        }
                    }
                }

                foreach (string folderMod in compilationFolders)
                {
                    string manifest = Path.Combine(folderMod, "manifest.json");
                    var mod = JsonConvert.DeserializeObject<RootModule>(File.ReadAllText(manifest));

                    mod.name = Path.GetFileName(folderMod);
                    mod.path = folderMod;

                    if (!mod.enable || CoreInit.modules.FirstOrDefault(i => i.name == mod.name) != null)
                        continue;

                    var build = CSharpEval.Compilation(mod);
                    if (build.assembly == null)
                    {
                        Console.WriteLine("\nerror compilation " + folderMod);
                        throw new Exception();
                    }

                    mod.hash = Fnv1a.Base64Url(build.sumhash);
                    cacheModuePaths.Add(mod.hash);
                    Console.WriteLine($"compilation {mod.name}");

                    mod.assembly = build.assembly;
                    mod.assemblyLoadContext = build.alc;
                    CoreInit.modules.Add(mod);

                    mvcBuilder.AddApplicationPart(mod.assembly);
                    WatchersDynamicModule(null, mvcBuilder, mod, build.path);
                }
                #endregion
            }
        }

        Console.WriteLine();
        #endregion

        #region clear cache module
        foreach (string path in Directory.GetFiles(Path.Combine("cache", "module"), ".*"))
        {
            string name = Path.GetFileName(path);
            if (!cacheModuePaths.Contains(name))
                File.Delete(path);
        }
        #endregion

        #region modules configure
        foreach (var mod in CoreInit.modules)
        {
            try
            {
                var initType = mod.assembly.GetTypes()
                    .FirstOrDefault(t => typeof(IModuleConfigure).IsAssignableFrom(t) && !t.IsAbstract && t.IsClass);

                if (initType != null)
                {
                    if (Activator.CreateInstance(initType) is not IModuleConfigure confInstance)
                        return;

                    confInstance.Configure(new ConfigureModel()
                    {
                        mvcBuilder = mvcBuilder,
                        services = services
                    });

                    Console.WriteLine($"configure module: {mod.name}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Configure module {mod.name}: {ex.Message}\n\n");
                throw new Exception();
            }
        }

        Console.WriteLine();
        #endregion
    }
    #endregion


    public void Configure(IApplicationBuilder app, IWebHostEnvironment env, IMemoryCache memory, IHttpClientFactory httpClientFactory, IHostApplicationLifetime applicationLifetime)
    {
        _app = app;
        memoryCache = memory;
        var init = CoreInit.conf;
        var mods = init.BaseModule;
        var midd = mods.Middlewares;

        Shared.Startup.Configure(app, memory);
        HybridCache.Configure(memory);
        HybridFileCache.Configure(memory);
        ProxyManager.Configure(memory);

        Http.httpClientFactory = httpClientFactory;

        #region Application Started / Stopping
        applicationLifetime.ApplicationStopping.Register(OnShutdown);

        applicationLifetime.ApplicationStarted.Register(() =>
        {
            if (!string.IsNullOrEmpty(init.listen.sock))
                _ = Bash.ComandAsync($"while [ ! -S /var/run/{init.listen.sock}.sock ]; do sleep 1; done && chmod 666 /var/run/{init.listen.sock}.sock").ConfigureAwait(false);
        });
        #endregion

        #region modules loaded
        foreach (var mod in CoreInit.modules)
        {
            try
            {
                LoadedModule(app, mod);
                Console.WriteLine($"loaded module: {mod.name}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\nModule {mod.name}: {ex.Message}\n");
                throw;
            }
        }
        #endregion

        #region EventListener
        if (EventListener.UpdateCurrentConf != null)
        {
            foreach (Action handler in EventListener.UpdateCurrentConf.GetInvocationList())
                handler();
        }
        #endregion

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect();

        File.WriteAllText("current.conf", JsonConvert.SerializeObject(CoreInit.CurrentConf, Formatting.Indented));

        Console.WriteLine("\nConfigure complete");

        #region UseExceptionHandler
        app.UseExceptionHandler(errorApp =>
        {
            errorApp.Run(async context =>
            {
                string targetLog = CoreInit.conf.exceptionHandlerLogTarget;
                if (string.IsNullOrEmpty(targetLog) || targetLog == "none")
                    return;

                var exceptionFeature = context.Features.Get<IExceptionHandlerPathFeature>();
                var exception = exceptionFeature?.Error;

                var sb = StringBuilderPool.Rent();

                try
                {
                    sb.AppendLine("\n[GlobalError]");
                    sb.AppendLine($"Time: {DateTime.Now.ToString()}");
                    sb.AppendLine($"Path: {context.Request.Path}");
                    sb.AppendLine($"Method: {context.Request.Method}");
                    sb.AppendLine($"TraceId: {context.TraceIdentifier}");

                    if (exception != null)
                    {
                        sb.AppendLine($"Message: {exception.Message}");
                        sb.AppendLine($"StackTrace: {exception.StackTrace}");
                    }

                    if (targetLog == "file")
                    {
                        try
                        {
                            if (_exceptionLogWriter == null)
                            {
                                lock (_exceptionLogInitLock)
                                {
                                    if (_exceptionLogWriter == null)
                                    {
                                        _exceptionLogFileStream = new FileStream(init.exceptionHandlerLogFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: PoolInvk.bufferSize, options: FileOptions.Asynchronous);
                                        _exceptionLogWriter = new StreamWriter(_exceptionLogFileStream, Encoding.UTF8, PoolInvk.bufferSize, leaveOpen: true) { AutoFlush = true };
                                    }
                                }
                            }

                            await _exceptionLogWriter.WriteAsync(SensitiveLog.Redact(sb.ToString()));
                        }
                        catch (Exception ex)
                        {
                            Serilog.Log.Error(ex, "{Class} {CatchId}", "Startup", "id_v7q7awx1");
                        }
                    }
                    else
                    {
                        Console.WriteLine(SensitiveLog.Redact(sb.ToString()));
                    }
                }
                finally
                {
                    StringBuilderPool.Return(sb);
                }

                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                context.Response.BodyWriter.Write("{\"error\":\"Internal server error\"}"u8);
            });
        });
        #endregion

        if (init.useDeveloperExceptionPage)
            app.UseDeveloperExceptionPage();

        #region UseForwardedHeaders
        var forwarded = new ForwardedHeadersOptions
        {
            ForwardLimit = null,
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };

        if (init.KnownProxies != null && init.KnownProxies.Count > 0)
        {
            foreach (var k in init.KnownProxies)
                forwarded.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse(k.ip), k.prefixLength));
        }

        app.UseForwardedHeaders(forwarded);
        #endregion

        app.UseCookiePolicy();
        app.UseBaseMod();
        app.UseModHeaders();
        app.UseRequestInfo();

        if (mods.nws)
        {
            app.Map("/nws", nwsApp =>
            {
                nwsApp.UseWAF();
                nwsApp.UseWebSockets();
                nwsApp.Run(NativeWebSocket.HandleWebSocketAsync);
            });
        }

        app.UseRouting();

        if (init.listen.compression)
            app.UseResponseCompression();

        app.UseStaticache();

        if (midd.anonymousRequest)
            app.UseAnonymousRequest();

        #region UseModule
        if (EventListener.Middleware != null)
            app.UseModule(first: true);

        if (EventListener.MiddlewareAsync != null)
            app.UseModuleAsync(first: true);
        #endregion

        #region UseOverrideResponse
        if (CoreInit.conf.overrideResponse?.Count > 0)
        {
            if (CoreInit.conf.overrideResponse.FirstOrDefault(i => i.firstEndpoint) != null)
                app.UseOverrideResponse(first: true);
        }
        #endregion

        #region proxy
        if (midd.proxy)
        {
            app.MapWhen(context => context.Request.Path.Value.StartsWith("/proxy/") || context.Request.Path.Value.StartsWith("/proxy-dash/"), proxyApp =>
            {
                proxyApp.UseProxyAPI();
            });
        }

        if (midd.proxyimg)
        {
            app.MapWhen(context => context.Request.Path.Value.StartsWith("/proxyimg"), proxyApp =>
            {
                proxyApp.UseProxyIMG();
            });
        }
        #endregion

        #region UseStaticFiles
        if (midd.staticFiles)
        {
            var contentTypeProvider = new FileExtensionContentTypeProvider();

            if (midd.staticFilesMappings != null)
            {
                foreach (var mapping in midd.staticFilesMappings)
                    contentTypeProvider.Mappings[mapping.Key] = mapping.Value;
            }

            app.UseStaticFiles(new StaticFileOptions
            {
                ServeUnknownFileTypes = midd.unknownStaticFiles,
                DefaultContentType = "application/octet-stream",
                ContentTypeProvider = contentTypeProvider,
                OnPrepareResponse = static ctx =>
                {
                    var path = ctx.Context.Request.Path.Value;
                    if (path == null || !path.StartsWith("/bookmarks/", StringComparison.OrdinalIgnoreCase))
                        return;

                    if (!CoreInit.conf.accsdb.enable || BookmarkStaticAllowed(ctx.Context))
                        return;

                    ctx.Context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Context.Response.ContentLength = 0;
                    ctx.Context.Response.Body = Stream.Null;
                }
            });
        }
        #endregion

        if (init.WAF.enable)
            app.UseWAF();

        app.UseAuthorization();
        app.UseAccsdb();

        #region UseModule
        if (EventListener.Middleware != null)
            app.UseModule(first: false);

        if (EventListener.MiddlewareAsync != null)
            app.UseModuleAsync(first: false);
        #endregion

        #region UseOverrideResponse
        if (CoreInit.conf.overrideResponse?.Count > 0)
        {
            if (CoreInit.conf.overrideResponse.FirstOrDefault(i => i.firstEndpoint == false) != null)
                app.UseOverrideResponse(first: false);
        }
        #endregion

        if (init.listen.LimitHttpRequests > 0)
            app.UseRateLimiter();

        if (init.openstat.enable)
            app.UseResponseAvgStatistics();

        app.UseStaticacheWriter();

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();
            endpoints.MapRchApi();
        });
    }


    #region OnShutdown
    void OnShutdown()
    {
        if (Program._reload)
            return;

        IsShutdown = true;
        Shared.Startup.IsShutdown = true;

        Task.WaitAll([
            Task.Run(Chromium.FullDispose),
            Task.Run(Firefox.FullDispose),
            Task.Run(NativeWebSocket.FullDispose),
            Task.Run(() => DisposeModule(null))
        ]);
    }
    #endregion

    #region WatchRebuildModule
    static readonly Dictionary<string, FileSystemWatcher> moduleWatchers = new();

    static readonly object moduleWatcherLock = new object();

    void WatchersDynamicModule(IApplicationBuilder app, IMvcBuilder mvcBuilder, RootModule mod, string path)
    {
        if (!mod.dynamic || !CoreInit.conf.DynamicModule)
            return;

        path = Path.GetFullPath(path);

        lock (moduleWatcherLock)
        {
            if (moduleWatchers.ContainsKey(path))
                return;

            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };

            watcher.Filters.Add("*.cs");

            CancellationTokenSource debounceCts = null;
            object debounceLock = new object();

            void Recompile(object sender, FileSystemEventArgs e)
            {
                string _file = e.FullPath.Replace("\\", "/").Replace(path.Replace("\\", "/"), "").Replace(Environment.CurrentDirectory.Replace("\\", "/"), "");
                if (Regex.IsMatch(_file, "(\\.vs|bin|obj|Properties)/", RegexOptions.IgnoreCase))
                    return;

                CancellationTokenSource cts;

                lock (debounceLock)
                {
                    debounceCts?.Cancel();
                    debounceCts = new CancellationTokenSource();
                    cts = debounceCts;
                }

                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);

                    if (cts.IsCancellationRequested)
                        return;

                    watcher.EnableRaisingEvents = false;

                    try
                    {
                        var build = CSharpEval.Compilation(mod);
                        if (build.assembly != null)
                        {
                            DisposeModule(mod);

                            var parts = mvcBuilder.PartManager.ApplicationParts
                                .OfType<AssemblyPart>()
                                .Where(p => p.Assembly == mod.assembly)
                                .ToList();

                            foreach (var part in parts)
                                mvcBuilder.PartManager.ApplicationParts.Remove(part);

                            mod.hash = Fnv1a.Base64Url(build.sumhash);
                            mod.assembly = build.assembly;
                            mod.assemblyLoadContext = build.alc;

                            LoadedModule(app, mod);

                            mvcBuilder.PartManager.ApplicationParts.Add(new AssemblyPart(mod.assembly));
                            DynamicActionDescriptorChangeProvider.Instance.NotifyChanges();

                            OnlineModuleEntry.EnsureCache(forced: true);
                            SisiModuleEntry.EnsureCache(forced: true);

                            Console.WriteLine("rebuild module: " + mod.name);
                        }
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Error(ex, "CatchId={CatchId}", "id_64a00701");
                        Console.WriteLine($"Failed to rebuild module {mod.name}: {ex.Message}");
                    }
                    finally
                    {
                        watcher.EnableRaisingEvents = true;
                    }
                });
            }

            watcher.Changed += Recompile;
            watcher.Created += Recompile;
            watcher.Deleted += Recompile;
            watcher.Renamed += Recompile;

            watcher.EnableRaisingEvents = true;
            moduleWatchers[path] = watcher;
        }
    }
    #endregion

    #region LoadedModule
    void LoadedModule(IApplicationBuilder app, RootModule mod)
    {
        if (mod == null)
            return;

        // Ищем тип, который реализует IModuleLoaded
        var initType = mod.assembly.GetTypes()
            .FirstOrDefault(t => typeof(IModuleLoaded).IsAssignableFrom(t) && !t.IsAbstract && t.IsClass);

        if (initType == null)
            return; // или лог

        // Создаем экземпляр
        if (Activator.CreateInstance(initType) is not IModuleLoaded initInstance)
            return;

        // Вызываем интерфейсный метод
        initInstance.Loaded(new InitspaceModel()
        {
            path = mod.path,
            nws = new NativeWebSocket(),
            configuration = Configuration,
            services = serviceCollection,
            app = app ?? _app
        });
    }
    #endregion

    #region DisposeModule
    void DisposeModule(RootModule module)
    {
        void Dispose(RootModule mod)
        {
            // Ищем тип, который реализует IModuleLoaded
            var initType = mod.assembly.GetTypes()
                .FirstOrDefault(t => typeof(IModuleLoaded).IsAssignableFrom(t) && !t.IsAbstract && t.IsClass);

            if (initType == null)
                return; // или лог

            // Создаем экземпляр
            if (Activator.CreateInstance(initType) is not IModuleLoaded initInstance)
                return;

            initInstance.Dispose();
        }

        if (module != null)
        {
            Dispose(module);

            module.assemblyLoadContext?.Unload();
            module.assemblyLoadContext = null;
            module.assembly = null;
        }
        else
        {
            if (CoreInit.modules?.Count > 0)
            {
                foreach (var mod in CoreInit.modules)
                    Dispose(mod);
            }
        }
    }
    #endregion

    static bool BookmarkStaticAllowed(HttpContext httpContext)
    {
        var requestInfo = httpContext.Features.Get<RequestModel>();
        if (requestInfo == null)
            return false;

        if (requestInfo.IsLocalRequest || requestInfo.IsAnonymousRequest)
            return true;

        var accsdb = CoreInit.conf.accsdb;
        string path = httpContext.Request.Path.Value ?? string.Empty;

        if (!string.IsNullOrEmpty(accsdb.whitepattern) && Regex.IsMatch(path, accsdb.whitepattern, RegexOptions.IgnoreCase))
            return true;

        if (requestInfo.user_uid != null && accsdb.white_uids != null && accsdb.white_uids.Contains(requestInfo.user_uid))
            return true;

        var user = requestInfo.user;
        if (user?.bypass_accsdb == true)
            return true;

        return user != null && !user.ban && DateTime.Now <= user.expires;
    }
}
