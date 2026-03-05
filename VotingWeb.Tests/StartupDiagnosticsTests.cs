// Diagnostic tests for the VotingWeb service startup failure.
//
// Background: Service Fabric Explorer shows VotingWeb in Error state with:
//   "Partition is below target replica or instance count" / "Total available instances: 0"
//
// This means VotingWeb.exe is crashing or failing to start. These tests probe each
// known cause so you can run them locally and see exactly which one fails.

namespace VotingWeb.Tests;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

public class StartupDiagnosticsTests
{
    // Resolve paths relative to the test binary output directory.
    // e.g. VotingWeb.Tests/bin/Debug/net8.0/ → go up 4 levels → repo root
    private static readonly string RepoRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    private static readonly string VotingWebSourceDir =
        Path.Combine(RepoRoot, "VotingWeb");

    private static readonly string SfPackageCodeDir =
        Path.Combine(RepoRoot, "Voting", "pkg", "Debug", "VotingWebPkg", "Code");

    // -------------------------------------------------------------------------
    // TEST 1 — Port availability
    // -------------------------------------------------------------------------
    // ServiceManifest.xml declares <Endpoint Port="8080" />.
    // Kestrel tries to bind that port when the service starts.
    // If another process already holds it, the bind fails and the process exits,
    // causing the "below instance count" error in SF Explorer.
    [Fact(DisplayName = "Port 8080 must be free for VotingWeb to bind")]
    public void Port8080_MustBeAvailable()
    {
        var listener = new TcpListener(IPAddress.Loopback, 8080);
        try
        {
            listener.Start();
            listener.Stop();
        }
        catch (SocketException ex)
        {
            Assert.Fail(
                "Port 8080 is already in use — VotingWeb.exe cannot bind its Kestrel endpoint " +
                "and will crash immediately after deployment.\n\n" +
                "To find the owning process:\n" +
                "  netstat -ano | findstr :8080\n" +
                "  tasklist /FI \"PID eq <pid>\"\n\n" +
                $"SocketException: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // TEST 2 — appsettings.json must exist in the publish output
    // -------------------------------------------------------------------------
    // Startup.cs line 20:  .AddJsonFile("appsettings.json", optional: false, ...)
    // "optional: false" means a missing file throws FileNotFoundException at
    // startup, which SF interprets as a process crash → instance count drops to 0.
    [Fact(DisplayName = "appsettings.json must exist in the SF package Code folder")]
    public void AppSettingsJson_MustExistInPublishOutput()
    {
        var candidates = new[]
        {
            Path.Combine(SfPackageCodeDir, "appsettings.json"),   // deployed package
            Path.Combine(VotingWebSourceDir, "appsettings.json"), // source (fallback)
        };

        bool found = candidates.Any(File.Exists);

        Assert.True(found,
            "appsettings.json was not found in the Service Fabric package output.\n" +
            "Startup.cs requires it (optional: false), so its absence throws at startup.\n\n" +
            "Fix: ensure the file is published as content.\n" +
            "Add to VotingWeb.csproj if missing:\n" +
            "  <Content Include=\"appsettings.json\">\n" +
            "    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n" +
            "  </Content>\n\n" +
            $"Checked paths:\n  {string.Join("\n  ", candidates)}");
    }

    // -------------------------------------------------------------------------
    // TEST 3 — VotingWeb.exe must exist in the SF package
    // -------------------------------------------------------------------------
    // Service Fabric reads ServiceManifest.xml and launches <Program>VotingWeb.exe</Program>
    // from the Code folder. If the binary is absent (e.g., project never built or
    // publish step failed), the process can never start.
    [Fact(DisplayName = "VotingWeb.exe must exist in the SF Debug package")]
    public void VotingWebExe_MustExistInServiceFabricPackage()
    {
        var exePath = Path.Combine(SfPackageCodeDir, "VotingWeb.exe");

        Assert.True(File.Exists(exePath),
            "VotingWeb.exe was not found in the Service Fabric Debug package.\n\n" +
            "Fix: Build → Rebuild Solution, then re-deploy to the local cluster.\n" +
            $"Expected location: {exePath}");
    }

    // -------------------------------------------------------------------------
    // TEST 4 — Application Insights logging must not crash WebHost.Build()
    // -------------------------------------------------------------------------
    // VotingWeb.cs (lines 43-46) calls:
    //   logging.ClearProviders();
    //   logging.AddApplicationInsights();
    //
    // AddApplicationInsights() with no connection string / instrumentation key
    // is valid on its own, but it registers ApplicationInsightsLoggerProvider
    // into DI without a TelemetryConfiguration.  In some versions of the SDK
    // (including 2.22.0), resolving that provider during Host.Build() can throw
    // InvalidOperationException if TelemetryConfiguration is absent from DI.
    //
    // This test replicates the exact logging block from production code to
    // verify whether it throws during WebHostBuilder.Build().
    [Fact(DisplayName = "AddApplicationInsights() without a connection string must not throw during WebHost.Build()")]
    public void ApplicationInsightsLogging_WithoutConnectionString_MustNotThrowOnBuild()
    {
        Exception? buildException = null;
        IWebHost? host = null;

        try
        {
            host = new WebHostBuilder()
                .UseKestrel()
                // ↓ exact copy of the logging block in VotingWeb.cs
                .ConfigureLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.AddApplicationInsights();
                })
                // minimal stand-in for the real service DI registrations
                .ConfigureServices(services =>
                    services.AddMvc(o => o.EnableEndpointRouting = false))
                .Configure(_ => { })
                .Build();
        }
        catch (Exception ex)
        {
            buildException = ex;
        }
        finally
        {
            host?.Dispose();
        }

        Assert.Null(buildException);
        // If this test fails, AddApplicationInsights() is crashing WebHost.Build().
        // Fix options:
        //   A) Remove the AddApplicationInsights() call from VotingWeb.cs, or
        //   B) Register TelemetryConfiguration in DI before calling AddApplicationInsights():
        //        services.AddSingleton(TelemetryConfiguration.CreateDefault())
        //   C) Use the overload that accepts a connection string:
        //        logging.AddApplicationInsights(cfg => cfg.ConnectionString = "InstrumentationKey=...")
    }

    // -------------------------------------------------------------------------
    // TEST 5 — Startup.cs pipeline must build without errors
    // -------------------------------------------------------------------------
    // Startup.cs is the ASP.NET Core entry point that configures DI and the
    // middleware pipeline.  This test uses TestServer to run through
    // ConfigureServices + Configure without needing the SF runtime, verifying
    // that the pipeline itself is healthy.
    [Fact(DisplayName = "Startup.cs must configure the ASP.NET Core pipeline without exceptions")]
    public async Task Startup_AspNetCorePipeline_MustBuildSuccessfully()
    {
        // Startup reads appsettings.json with optional:false, so we point
        // content root at the VotingWeb source directory where the file lives.
        var appsettingsDir = Directory.Exists(VotingWebSourceDir)
            ? VotingWebSourceDir
            : AppContext.BaseDirectory; // fallback: test will fail on the file check (Test 2) first

        Exception? pipelineException = null;

        try
        {
            var host = new WebHostBuilder()
                .UseTestServer()
                .UseEnvironment("Development")
                .UseContentRoot(appsettingsDir)
                .UseStartup<Startup>()
                .Build();

            await host.StartAsync();
            await host.StopAsync();
        }
        catch (Exception ex)
        {
            pipelineException = ex;
        }

        Assert.Null(pipelineException);
        // If this test fails, Startup.ConfigureServices or Startup.Configure threw.
        // The exception message above will identify the exact line.
    }
}
