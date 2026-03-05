---
languages:
- csharp
products:
- azure
- azure-service-fabric
page_type: sample
description: "The quickstart contains an application with multiple services demonstrating the concepts of service communication and use of reliable dictionaries."
---

# Service Fabric .NET Quickstart

A voting application built with ASP.NET Core and Azure Service Fabric, demonstrating service communication and stateful storage with Reliable Collections.

---

## What is Service Fabric?

**Azure Service Fabric** is a distributed systems platform that packages, deploys, and manages microservices across a cluster of machines. Think of it like a container orchestrator (similar to Kubernetes), but designed specifically for stateful services.

Key concepts used in this project:

| Concept | What it means |
|---|---|
| **Cluster** | A set of virtual machines (nodes) that host your services. Azure manages load balancing, failover, and health monitoring across them. |
| **Application** | A named collection of services deployed together. Here: `fabric:/Voting`. |
| **Service** | A unit of code that runs inside the cluster. This app has two: `VotingWeb` (stateless) and `VotingData` (stateful). |
| **Stateless service** | A service with no memory between requests — any instance can handle any request. `VotingWeb` is stateless; it serves the web UI and proxies API calls. |
| **Stateful service** | A service that keeps its own data on-disk using **Reliable Collections** (a distributed dictionary/queue). `VotingData` is stateful; it stores the vote counts. |
| **Partition** | Stateful services split their data across partitions for scale. `VotingData` uses 26 partitions (one per letter A–Z). |
| **Replica** | Each partition keeps multiple copies (replicas) across nodes for high availability. One replica is Primary (handles writes), others are Secondary (read-only replicas). |
| **Service Fabric Explorer** | A web UI at `https://<cluster>:19080` that shows the health of every application, service, partition, and replica in real time. |
| **Reverse Proxy** | Service Fabric's built-in HTTP proxy (port `19081`) lets services call each other by name without hardcoding IPs. `VotingWeb` uses it to reach `VotingData`. |
| **ServiceManifest.xml** | Declares what a service needs: its executable, ports, and config. Lives in `PackageRoot/` inside each service project. |
| **ApplicationManifest.xml** | Declares what services make up the application and how to compose them. Lives in `Voting/ApplicationPackageRoot/`. |

---

## Project structure

```
Voting.sln
├── Voting/                         # Service Fabric application project (.sfproj)
│   ├── ApplicationPackageRoot/
│   │   └── ApplicationManifest.xml # Declares VotingWeb + VotingData services
│   ├── ApplicationParameters/
│   │   ├── Local.1Node.xml         # Parameters for single-node local cluster
│   │   ├── Local.5Node.xml         # Parameters for five-node local cluster
│   │   └── Cloud.xml               # Parameters for Azure cluster
│   └── PublishProfiles/
│       ├── Local.1Node.xml         # Deploy to local 1-node cluster
│       ├── Local.5Node.xml         # Deploy to local 5-node cluster
│       └── Cloud.xml               # Deploy to Azure (connection endpoint + cert)
│
├── VotingWeb/                      # Stateless ASP.NET Core service (web front-end)
│   ├── PackageRoot/ServiceManifest.xml   # Declares port 8080, VotingWeb.exe
│   ├── VotingWeb.cs                # Service entry point — starts Kestrel listener
│   ├── Startup.cs                  # ASP.NET Core DI + middleware configuration
│   └── Controllers/
│       ├── HomeController.cs       # Serves the SPA (Index.cshtml)
│       └── VotesController.cs      # REST API — proxies to VotingData via reverse proxy
│
├── VotingData/                     # Stateful service (vote storage)
│   ├── PackageRoot/ServiceManifest.xml   # Declares port 8081
│   └── Controllers/
│       └── VoteDataController.cs   # REST API — reads/writes Reliable Dictionary
│
├── ARM/
│   ├── cluster.json                # ARM template to provision the SF cluster in Azure
│   ├── cluster.parameters.json     # Parameters for the cluster template
│   ├── UserApp.json                # ARM template to deploy the Voting app type
│   └── UserApp.Parameters.json     # Parameters for the app template
│
└── VotingWeb.Tests/                # Diagnostic xUnit tests (see "Troubleshooting" below)
    └── StartupDiagnosticsTests.cs
```

---

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download)
- [Service Fabric SDK](https://learn.microsoft.com/azure/service-fabric/service-fabric-get-started) (installs the local cluster and Visual Studio tooling)
- Visual Studio 2022 with the **Azure development** and **Service Fabric** workloads
- Azure subscription (for cloud deployment)

---

## Run locally

The Service Fabric SDK installs a **local cluster** on your machine (a mini version of a real cluster running as Windows services). The cluster manager lives in the system tray.

1. **Start the local cluster** — right-click the Service Fabric icon in the system tray → *Start Local Cluster*. Choose 1-node for fast iteration.

2. **Deploy from Visual Studio** — right-click the `Voting` project → *Publish* → select `PublishProfiles\Local.1Node.xml` → click *Publish*.

3. **Open the app** at `http://localhost:8080`.

4. **Monitor health** in Service Fabric Explorer at `http://localhost:19080`.

### What "Publish" does

Visual Studio packages the services into a `.sfpkg` bundle, copies it to the cluster's image store, registers the application type, and creates an application instance. On subsequent publishes with *Upgrade the Application* checked, it performs a rolling upgrade with zero downtime.

---

## Deploy to Azure

### Step 1 — Provision the cluster

The cluster infrastructure (VMs, networking, load balancer, NSG, Key Vault certificate) is defined in [ARM/cluster.json](ARM/cluster.json).

```bash
az deployment group create \
  --resource-group <your-resource-group> \
  --template-file ARM/cluster.json \
  --parameters ARM/cluster.parameters.json \
  --parameters adminPassword="<strong-password>"
```

Fill in the three placeholder values in [ARM/cluster.parameters.json](ARM/cluster.parameters.json) before deploying:
- `certificateThumbprint` — thumbprint of your cluster certificate
- `sourceVaultValue` — resource ID of your Key Vault
- `certificateUrlValue` — URL of the certificate secret in Key Vault

The certificate secures the cluster management endpoint (port `19000`) and node-to-node communication. It must be stored in **Azure Key Vault** and installed in the `CurrentUser\My` certificate store on your local machine so that Visual Studio and the Service Fabric PowerShell tools can authenticate.

### Step 2 — Configure Cloud.xml

[Voting/PublishProfiles/Cloud.xml](Voting/PublishProfiles/Cloud.xml) already contains the connection parameters. Update `ConnectionEndpoint` if your cluster name or region differs.

### Step 3 — Publish from Visual Studio

1. Right-click the `Voting` project → *Publish*
2. Select target profile `PublishProfiles\Cloud.xml`
3. Confirm the connection endpoint shows a green checkmark (cluster reachable)
4. Click *Publish*

---

## How the services communicate

```
Browser
  │  HTTP :8080
  ▼
VotingWeb (stateless, 1 instance)
  │  HTTP via SF Reverse Proxy :19081
  │  http://localhost:19081/Voting/VotingData/api/VoteData?PartitionKey=<n>&PartitionKind=Int64Range
  ▼
VotingData (stateful, 26 partitions, 3 replicas each)
  │  Reliable Dictionary (persisted to disk)
  ▼
  Vote counts stored durably
```

`VotingWeb` never talks to `VotingData` directly by IP. Instead it calls the **Service Fabric Reverse Proxy** with the service name and a partition key. SF resolves which node holds the primary replica for that partition and routes the request there automatically, even if nodes fail and replicas move.

The partition key is derived from the first letter of the vote name (A=0, B=1, … Z=25), spreading votes across the 26 partitions.

---

## Troubleshooting

### Service Fabric Explorer shows "Partition is below target replica or instance count"

This means a service process (`VotingWeb.exe` or `VotingData.exe`) is crashing on startup. Service Fabric reports it as a health error because the actual number of running instances is below the configured minimum.

Run the diagnostic tests to identify the cause:

```bash
dotnet test VotingWeb.Tests/VotingWeb.Tests.csproj
```

The five tests in [VotingWeb.Tests/StartupDiagnosticsTests.cs](VotingWeb.Tests/StartupDiagnosticsTests.cs) probe each known root cause and print a specific, actionable message when they fail:

| Test | What it checks | Common fix |
|---|---|---|
| `Port8080_MustBeAvailable` | Is port 8080 free? | Find and stop the process: `netstat -ano \| findstr :8080` |
| `AppSettingsJson_MustExistInPublishOutput` | Is `appsettings.json` in the SF package `Code/` folder? | Rebuild and redeploy |
| `VotingWebExe_MustExistInServiceFabricPackage` | Is `VotingWeb.exe` present in the package? | Rebuild and redeploy |
| `ApplicationInsightsLogging_WithoutConnectionString_MustNotThrowOnBuild` | Does `AddApplicationInsights()` crash `WebHost.Build()`? | Remove or configure the AI logger |
| `Startup_AspNetCorePipeline_MustBuildSuccessfully` | Does `Startup.cs` configure ASP.NET Core without exceptions? | Check the exception message for the exact line |

For deeper diagnosis, check **Windows Event Viewer** → *Applications and Services Logs* → *Microsoft-ServiceFabric* → *Admin* for the raw exception from the service process.

### Azure deployment fails with `MinimumApiVersionNotSpecifiedForAccessRuleExtendedProperties`

The original cluster template used API version `2015-06-15` for the NSG resource, but NSG security rules that reference Azure service tags (like `"VirtualNetwork"`) require API version `2017-06-01` or later.

The fixed template at [ARM/cluster.json](ARM/cluster.json) resolves this by adding a `nsgApiVersion` variable set to `"2017-06-01"` and using it on the NSG resource.

### Visual Studio publish dialog shows a red ✖ next to the cluster endpoint

The cluster certificate is not installed locally. Export the PFX from Azure Key Vault and install it into `CurrentUser\My`:

```powershell
# Install the certificate from a PFX file
Import-PfxCertificate -FilePath cluster-cert.pfx -CertStoreLocation Cert:\CurrentUser\My
```

---

## References

- [Service Fabric .NET quickstart (official docs)](https://docs.microsoft.com/en-us/azure/service-fabric/service-fabric-quickstart-dotnet)
- [Service Fabric documentation](https://docs.microsoft.com/azure/service-fabric/)
- [Reliable Collections overview](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections)
- [Service Fabric reverse proxy](https://learn.microsoft.com/azure/service-fabric/service-fabric-reverseproxy)
