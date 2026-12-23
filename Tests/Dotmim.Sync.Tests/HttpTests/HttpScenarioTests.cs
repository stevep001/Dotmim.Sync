using Dotmim.Sync.Enumerations;
using Dotmim.Sync.Tests.Core;
using Dotmim.Sync.Tests.Fixtures;
using Dotmim.Sync.Tests.Misc;
using Dotmim.Sync.Tests.Models;
using Dotmim.Sync.Web.Client;
using Dotmim.Sync.Web.Server;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace Dotmim.Sync.Tests.IntegrationTests
{
    /// <summary>
    /// Filters, server-side conflict and error handling, and the client-visible exception types, all
    /// exercised through <see cref="WebServerAgent"/> and <see cref="WebRemoteOrchestrator"/>. The TCP
    /// suites cover the same features without the HTTP layer, which serializes scopes, parameters,
    /// conflicts and errors differently.
    /// </summary>
    public abstract class HttpScenarioTests : DatabaseTest, IClassFixture<DatabaseServerFixture>, IDisposable
    {
        private readonly CoreProvider serverProvider;
        private readonly IEnumerable<CoreProvider> clientsProvider;

        protected HttpScenarioTests(ITestOutputHelper output, DatabaseServerFixture fixture)
            : base(output, fixture)
        {
            this.serverProvider = this.GetServerProvider();
            this.clientsProvider = this.GetClientProviders();
        }

        private static SyncOptions NewClientOptions() => new SyncOptions
        {
            DisableConstraintsOnApplyChanges = true,
            TransactionMode = TransactionMode.PerBatch,
            ErrorResolutionPolicy = ErrorResolution.Throw,
        };

        private static SyncOptions NewServerOptions() => new SyncOptions
        {
            DisableConstraintsOnApplyChanges = true,
            TransactionMode = TransactionMode.AllOrNothing,
            ErrorResolutionPolicy = ErrorResolution.Throw,
        };

        /// <summary>
        /// Starts the test Kestrel server. <paramref name="configure"/> runs on the per-request
        /// <see cref="WebServerAgent"/>, the same hook a host uses to attach interceptors.
        /// </summary>
        private string StartServer(SyncSetup setup, SyncOptions serverOptions, Action<WebServerAgent> configure = null)
        {
            this.Kestrel.AddSyncServer(this.serverProvider, setup, serverOptions);

            if (configure == null)
                return this.Kestrel.Run();

            return this.Kestrel.Run(async context =>
            {
                var webServerAgent = context.RequestServices.GetRequiredService<WebServerAgent>();
                configure(webServerAgent);
                await webServerAgent.HandleRequestAsync(context);
            });
        }

        private static List<Exception> ExceptionChain(Exception exception)
        {
            var chain = new List<Exception>();
            for (var current = exception; current != null; current = current.InnerException)
                chain.Add(current);
            return chain;
        }

        // ------------------------------------------------------------------------
        // Filters
        // ------------------------------------------------------------------------

        [Fact]
        public async Task Filter_InitialSync_DownloadsOnlyFilteredRows()
        {
            var serviceUri = this.StartServer(this.GetFilteredSetup(), NewServerOptions());
            var rowsCount = this.serverProvider.GetDatabaseFilteredRowsCount();

            foreach (var clientProvider in this.clientsProvider)
            {
                await clientProvider.DropAllTablesAsync(true);

                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());
                var s = await agent.SynchronizeAsync(this.GetFilterParameters());

                Assert.Equal(rowsCount, s.TotalChangesDownloadedFromServer);
                Assert.Equal(rowsCount, s.TotalChangesAppliedOnClient);
                Assert.Equal(0, s.TotalChangesUploadedToServer);
                Assert.Equal(rowsCount, clientProvider.GetDatabaseFilteredRowsCount());
            }
        }

        [Fact]
        public async Task Filter_ServerInserts_OnlyMatchingRowsAreDownloaded()
        {
            var serviceUri = this.StartServer(this.GetFilteredSetup(), NewServerOptions());
            var parameters = this.GetFilterParameters();

            foreach (var clientProvider in this.clientsProvider)
                await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync(parameters);

            var inFilterAddress = await this.serverProvider.AddAddressAsync();
            var inFilterCustomerAddress = await this.serverProvider.AddCustomerAddressAsync(inFilterAddress.AddressId, AdventureWorksContext.CustomerId1ForFilter);
            var outOfFilterAddress = await this.serverProvider.AddAddressAsync();
            var outOfFilterCustomerAddress = await this.serverProvider.AddCustomerAddressAsync(outOfFilterAddress.AddressId, AdventureWorksContext.CustomerId2ForFilter);

            foreach (var clientProvider in this.clientsProvider)
            {
                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());
                var s = await agent.SynchronizeAsync(parameters);

                Assert.Equal(2, s.TotalChangesDownloadedFromServer);
                Assert.Equal(2, s.TotalChangesAppliedOnClient);
                Assert.Equal(0, s.TotalChangesUploadedToServer);

                Assert.NotNull(await clientProvider.GetAddressAsync(inFilterAddress.AddressId));
                Assert.NotNull(await clientProvider.GetCustomerAddressAsync(inFilterCustomerAddress.AddressId, inFilterCustomerAddress.CustomerId));
                Assert.Null(await clientProvider.GetAddressAsync(outOfFilterAddress.AddressId));
                Assert.Null(await clientProvider.GetCustomerAddressAsync(outOfFilterCustomerAddress.AddressId, outOfFilterCustomerAddress.CustomerId));
            }
        }

        [Fact]
        public async Task Filter_ClientInserts_AreUploaded()
        {
            var serviceUri = this.StartServer(this.GetFilteredSetup(), NewServerOptions());
            var parameters = this.GetFilterParameters();

            foreach (var clientProvider in this.clientsProvider)
                await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync(parameters);

            var addressId = 100;
            foreach (var clientProvider in this.clientsProvider)
            {
                var address = await clientProvider.AddAddressAsync(addressId++);
                await clientProvider.AddCustomerAddressAsync(address.AddressId, AdventureWorksContext.CustomerId1ForFilter);

                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());
                var s = await agent.SynchronizeAsync(parameters);

                Assert.Equal(2, s.TotalChangesUploadedToServer);
                Assert.Equal(2, s.TotalChangesAppliedOnServer);
                Assert.Equal(0, s.TotalResolvedConflicts);

                Assert.NotNull(await this.serverProvider.GetAddressAsync(address.AddressId));
                Assert.NotNull(await this.serverProvider.GetCustomerAddressAsync(address.AddressId, AdventureWorksContext.CustomerId1ForFilter));
            }
        }

        [Fact]
        public async Task Filter_ServerDelete_IsDownloadedAsTombstone()
        {
            var serviceUri = this.StartServer(this.GetFilteredSetup(), NewServerOptions());
            var parameters = this.GetFilterParameters();

            foreach (var clientProvider in this.clientsProvider)
            {
                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());
                await agent.SynchronizeAsync(parameters);

                // Product is filtered by a custom where that keeps rows with a category, and tombstones.
                var productCategory = await this.serverProvider.AddProductCategoryAsync();
                var product = await this.serverProvider.AddProductAsync(productCategoryId: productCategory.ProductCategoryId);

                var s = await agent.SynchronizeAsync(parameters);
                Assert.Equal(2, s.TotalChangesDownloadedFromServer);
                Assert.NotNull(await clientProvider.GetProductAsync(product.ProductId));

                await this.serverProvider.DeleteProductAsync(product.ProductId);

                s = await agent.SynchronizeAsync(parameters);

                Assert.Equal(1, s.TotalChangesDownloadedFromServer);
                Assert.Equal(1, s.TotalChangesAppliedOnClient);
                Assert.Single(s.ChangesAppliedOnClient.TableChangesApplied);
                Assert.Equal(SyncRowState.Deleted, s.ChangesAppliedOnClient.TableChangesApplied[0].State);
                Assert.Null(await clientProvider.GetProductAsync(product.ProductId));
            }
        }

        [Fact]
        public async Task Filter_DifferentParameterValues_SelectDifferentRows()
        {
            var serviceUri = this.StartServer(this.GetFilteredSetup(), NewServerOptions());
            var rowsCount1 = this.serverProvider.GetDatabaseFilteredRowsCount();
            var rowsCount2 = this.serverProvider.GetDatabaseFilteredRowsCount(AdventureWorksContext.CustomerId2ForFilter);
            Assert.NotEqual(rowsCount1, rowsCount2);
            var parameters2 = new SyncParameters(
                ("CustomerID", AdventureWorksContext.CustomerId2ForFilter),
                ("custID", AdventureWorksContext.CustomerId2ForFilter));

            foreach (var clientProvider in this.clientsProvider)
            {
                var s = await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions())
                    .SynchronizeAsync(this.GetFilterParameters());
                Assert.Equal(rowsCount1, s.TotalChangesDownloadedFromServer);

                // A second parameter set is a separate client scope on the same database.
                s = await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions())
                    .SynchronizeAsync(parameters2);
                Assert.Equal(rowsCount2, s.TotalChangesDownloadedFromServer);
                Assert.Equal(rowsCount2, clientProvider.GetDatabaseFilteredRowsCount(AdventureWorksContext.CustomerId2ForFilter));
            }
        }

        [Fact]
        public async Task Filter_Snapshot_IsServedOverHttpForMatchingParameters()
        {
            var setup = this.GetFilteredSetup();
            var parameters = this.GetFilterParameters();

            var serverOptions = NewServerOptions();
            serverOptions.SnapshotsDirectory = Path.Combine(Environment.CurrentDirectory, HelperDatabase.GetRandomName());
            serverOptions.BatchSize = 3000;

            await new RemoteOrchestrator(this.serverProvider, serverOptions).CreateSnapshotAsync(setup, parameters);

            var serviceUri = this.StartServer(setup, serverOptions);

            // Added after the snapshot, so it comes down as a regular change on top of it.
            var productCategoryAfterSnapshot = await this.serverProvider.AddProductCategoryAsync();
            var rowsCount = this.serverProvider.GetDatabaseFilteredRowsCount();

            foreach (var clientProvider in this.clientsProvider)
            {
                await clientProvider.DropAllTablesAsync(true);

                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());
                var s = await agent.SynchronizeAsync(parameters);

                Assert.Equal(rowsCount - 1, s.SnapshotChangesAppliedOnClient.TotalAppliedChanges);
                Assert.Equal(1, s.ChangesAppliedOnClient.TotalAppliedChanges);
                Assert.Equal(rowsCount, clientProvider.GetDatabaseFilteredRowsCount());
                Assert.NotNull(await clientProvider.GetProductCategoryAsync(productCategoryAfterSnapshot.ProductCategoryId));
            }
        }

        // ------------------------------------------------------------------------
        // Server-side conflict resolution
        // ------------------------------------------------------------------------

        private async Task<string> GenerateUpdateUpdateConflictAsync(CoreProvider clientProvider, string serviceUri)
        {
            var productCategoryId = HelperDatabase.GetRandomName().ToUpperInvariant().Substring(0, 6);
            await this.serverProvider.AddProductCategoryAsync(productCategoryId);

            await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync();

            var pc = await this.serverProvider.GetProductCategoryAsync(productCategoryId);
            pc.Name = "SRV " + HelperDatabase.GetRandomName();
            await this.serverProvider.UpdateProductCategoryAsync(pc);

            pc = await clientProvider.GetProductCategoryAsync(productCategoryId);
            pc.Name = "CLI " + HelperDatabase.GetRandomName();
            await clientProvider.UpdateProductCategoryAsync(pc);

            return productCategoryId;
        }

        [Fact]
        public async Task Conflict_DefaultPolicy_ServerWins()
        {
            var serviceUri = this.StartServer(this.GetSetup(), NewServerOptions());

            foreach (var clientProvider in this.clientsProvider)
            {
                var productCategoryId = await this.GenerateUpdateUpdateConflictAsync(clientProvider, serviceUri);

                var s = await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync();

                Assert.Equal(1, s.TotalChangesUploadedToServer);
                Assert.Equal(1, s.TotalChangesDownloadedFromServer);
                Assert.Equal(1, s.TotalResolvedConflicts);
                Assert.StartsWith("SRV", (await clientProvider.GetProductCategoryAsync(productCategoryId)).Name);
                Assert.StartsWith("SRV", (await this.serverProvider.GetProductCategoryAsync(productCategoryId)).Name);
            }
        }

        [Fact]
        public async Task Conflict_ServerPolicyClientWins_ClientValueIsKept()
        {
            var serviceUri = this.StartServer(this.GetSetup(), NewServerOptions(),
                agent => agent.Options.ConflictResolutionPolicy = ConflictResolutionPolicy.ClientWins);

            foreach (var clientProvider in this.clientsProvider)
            {
                var productCategoryId = await this.GenerateUpdateUpdateConflictAsync(clientProvider, serviceUri);

                var s = await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync();

                Assert.Equal(1, s.TotalChangesUploadedToServer);
                Assert.Equal(0, s.TotalChangesDownloadedFromServer);
                Assert.Equal(1, s.TotalResolvedConflicts);
                Assert.StartsWith("CLI", (await clientProvider.GetProductCategoryAsync(productCategoryId)).Name);
                Assert.StartsWith("CLI", (await this.serverProvider.GetProductCategoryAsync(productCategoryId)).Name);
            }
        }

        [Fact(Skip = "Known defect: with a ClientWins server, the client resolves the merged row with the reversed policy and keeps its own row.")]
        public async Task Conflict_ServerHandlerMergeRow_MergedRowReachesBothSides()
        {
            var handlerCalls = 0;
            var serviceUri = this.StartServer(this.GetSetup(), NewServerOptions(), agent =>
            {
                agent.Options.ConflictResolutionPolicy = ConflictResolutionPolicy.ClientWins;
                agent.RemoteOrchestrator.OnApplyChangesConflictOccured(async args =>
                {
                    handlerCalls++;
                    var conflict = await args.GetSyncConflictAsync();

                    // On the server, local is the server row and remote is the uploaded client row.
                    Assert.Equal(ConflictType.RemoteExistsLocalExists, conflict.Type);
                    Assert.StartsWith("SRV", conflict.LocalRow["Name"].ToString());
                    Assert.StartsWith("CLI", conflict.RemoteRow["Name"].ToString());
                    Assert.Equal(ConflictResolution.ClientWins, args.Resolution);

                    args.Resolution = ConflictResolution.MergeRow;
                    args.FinalRow["Name"] = "MERGED " + conflict.LocalRow["Name"];
                });
            });

            foreach (var clientProvider in this.clientsProvider)
            {
                handlerCalls = 0;
                var productCategoryId = await this.GenerateUpdateUpdateConflictAsync(clientProvider, serviceUri);

                var s = await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync();

                Assert.Equal(1, handlerCalls);
                Assert.Equal(1, s.TotalChangesUploadedToServer);
                Assert.Equal(1, s.TotalChangesDownloadedFromServer);
                Assert.Equal(1, s.TotalResolvedConflicts);
                var serverName = (await this.serverProvider.GetProductCategoryAsync(productCategoryId)).Name;
                Assert.StartsWith("MERGED SRV", serverName);
                Assert.Equal(serverName, (await clientProvider.GetProductCategoryAsync(productCategoryId)).Name);
            }
        }

        [Theory]
        [InlineData(null, "SRV")]
        [InlineData(ConflictResolution.ClientWins, "SRV")]
        [InlineData(ConflictResolution.ServerWins, "CLI")]
        public async Task Conflict_DownloadOnlyClientHandler_ResolutionIsFromTheServerFrame(ConflictResolution? clientResolution, string expectedPrefix)
        {
            var setup = this.GetSetup();
            foreach (var table in setup.Tables)
                table.SyncDirection = SyncDirection.DownloadOnly;

            var serviceUri = this.StartServer(setup, NewServerOptions());

            foreach (var clientProvider in this.clientsProvider)
            {
                var productCategoryId = await this.GenerateUpdateUpdateConflictAsync(clientProvider, serviceUri);

                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());
                ConflictResolution? defaultResolution = null;
                agent.LocalOrchestrator.OnApplyChangesConflictOccured(args =>
                {
                    defaultResolution = args.Resolution;
                    if (clientResolution.HasValue)
                        args.Resolution = clientResolution.Value;
                });

                var s = await agent.SynchronizeAsync();

                Assert.Equal(0, s.TotalChangesUploadedToServer);
                Assert.Equal(1, s.TotalChangesDownloadedFromServer);

                // On the client, ClientWins applies the incoming server row and ServerWins keeps the local row.
                Assert.Equal(ConflictResolution.ClientWins, defaultResolution);
                Assert.StartsWith(expectedPrefix, (await clientProvider.GetProductCategoryAsync(productCategoryId)).Name);
                Assert.StartsWith("SRV", (await this.serverProvider.GetProductCategoryAsync(productCategoryId)).Name);
            }
        }

        /// <summary>
        /// The client owns the row and only uploads it; the server owns one column the client never receives.
        /// A server handler merges on conflict so the client's row is stored with the server's column kept.
        /// The merge only protects the column once. The server reads its timestamp after applying the upload,
        /// so the merged row is no newer than the client's last sync: the next upload of the row is not a
        /// conflict and overwrites the column. This is the library working as designed, pinned here because
        /// a merge handler alone looks like it protects the column.
        /// </summary>
        [Fact]
        public async Task Conflict_UploadOnlyServerMergeRow_ServerOwnedColumnIsLostOnTheNextUpload()
        {
            const string serverOwnedValue = "SRV OWNED";

            var setup = this.GetSetup();
            foreach (var table in setup.Tables)
                table.SyncDirection = SyncDirection.UploadOnly;

            var handlerCalls = 0;
            var serviceUri = this.StartServer(setup, NewServerOptions(), agent =>
            {
                agent.Options.ConflictResolutionPolicy = ConflictResolutionPolicy.ClientWins;
                agent.RemoteOrchestrator.OnApplyChangesConflictOccured(async args =>
                {
                    handlerCalls++;
                    var conflict = await args.GetSyncConflictAsync();

                    // On the server, local is the server row; the final row starts as the uploaded client row.
                    args.Resolution = ConflictResolution.MergeRow;
                    args.FinalRow["Attribute With Space"] = conflict.LocalRow["Attribute With Space"];
                });
            });

            foreach (var clientProvider in this.clientsProvider)
            {
                handlerCalls = 0;
                Task<SyncResult> SyncAsync() => new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync();

                await SyncAsync();

                var productCategoryId = HelperDatabase.GetRandomName().ToUpperInvariant().Substring(0, 6);
                await clientProvider.AddProductCategoryAsync(productCategoryId);
                var s = await SyncAsync();
                Assert.Equal(1, s.TotalChangesUploadedToServer);

                var pc = await this.serverProvider.GetProductCategoryAsync(productCategoryId);
                pc.AttributeWithSpace = serverOwnedValue;
                await this.serverProvider.UpdateProductCategoryAsync(pc);

                // First client edit after the server wrote its column: a conflict, resolved by the merge.
                pc = await clientProvider.GetProductCategoryAsync(productCategoryId);
                pc.Name = "CLI 1 " + HelperDatabase.GetRandomName();
                await clientProvider.UpdateProductCategoryAsync(pc);
                s = await SyncAsync();

                Assert.Equal(1, handlerCalls);
                Assert.Equal(1, s.TotalChangesUploadedToServer);
                Assert.Equal(1, s.TotalResolvedConflicts);
                pc = await this.serverProvider.GetProductCategoryAsync(productCategoryId);
                Assert.StartsWith("CLI 1", pc.Name);
                Assert.Equal(serverOwnedValue, pc.AttributeWithSpace);

                // Second client edit of the same row. The client still has no value for the server's column.
                pc = await clientProvider.GetProductCategoryAsync(productCategoryId);
                Assert.Null(pc.AttributeWithSpace);
                pc.Name = "CLI 2 " + HelperDatabase.GetRandomName();
                await clientProvider.UpdateProductCategoryAsync(pc);
                s = await SyncAsync();

                Assert.Equal(1, handlerCalls);
                Assert.Equal(1, s.TotalChangesUploadedToServer);
                Assert.Equal(0, s.TotalResolvedConflicts);
                pc = await this.serverProvider.GetProductCategoryAsync(productCategoryId);
                Assert.StartsWith("CLI 2", pc.Name);
                Assert.Null(pc.AttributeWithSpace);
            }
        }

        // ------------------------------------------------------------------------
        // Server-side apply errors
        // ------------------------------------------------------------------------

        /// <summary>
        /// The client uploads a valid category and a product in it. The server rewrites the product's
        /// category to one that does not exist, so applying Product fails after ProductCategory was applied.
        /// </summary>
        private string StartServerThatBreaksProductForeignKey(SyncOptions serverOptions, Action<WebServerAgent> configure = null)
        {
            serverOptions.DisableConstraintsOnApplyChanges = false;

            return this.StartServer(this.GetSetup(), serverOptions, agent =>
            {
                agent.RemoteOrchestrator.OnRowsChangesApplying(args =>
                {
                    foreach (var row in args.SyncRows)
                    {
                        if (row.SchemaTable.TableName == "Product" && row["ProductCategoryID"] != null)
                            row["ProductCategoryID"] = "NOPE01";
                    }
                });
                configure?.Invoke(agent);
            });
        }

        [Fact]
        public async Task Error_AllOrNothingWithThrow_RollsBackEveryTableOnServer()
        {
            var productCategoriesAppliedOnServer = 0;
            var serviceUri = this.StartServerThatBreaksProductForeignKey(NewServerOptions(), agent =>
                agent.RemoteOrchestrator.OnTableChangesApplied(args =>
                {
                    if (args.TableChangesApplied.TableName == "ProductCategory")
                        productCategoriesAppliedOnServer += args.TableChangesApplied.Applied;
                }));

            foreach (var clientProvider in this.clientsProvider)
            {
                await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync();
                productCategoriesAppliedOnServer = 0;

                var productCategory = await clientProvider.AddProductCategoryAsync();
                var product = await clientProvider.AddProductAsync(productCategoryId: productCategory.ProductCategoryId);

                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());
                var exception = await Assert.ThrowsAsync<HttpSyncWebException>(() => agent.SynchronizeAsync());

                // The category was applied inside the transaction before Product failed, then rolled back.
                Assert.Equal(1, productCategoriesAppliedOnServer);
                Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
                Assert.NotNull(await clientProvider.GetProductCategoryAsync(productCategory.ProductCategoryId));
                Assert.Null(await this.serverProvider.GetProductCategoryAsync(productCategory.ProductCategoryId));
                Assert.Null(await this.serverProvider.GetProductAsync(product.ProductId));
            }
        }

        [Fact]
        public async Task Error_ServerHandlerContinueOnError_SyncCompletesAndHandlerSeesTheRow()
        {
            var failedTables = new List<string>();
            var serviceUri = this.StartServerThatBreaksProductForeignKey(NewServerOptions(), agent =>
                agent.RemoteOrchestrator.OnApplyChangesErrorOccured(args =>
                {
                    failedTables.Add(args.ErrorRow.SchemaTable.TableName);
                    Assert.NotNull(args.Exception);
                    args.Resolution = ErrorResolution.ContinueOnError;
                }));

            foreach (var clientProvider in this.clientsProvider)
            {
                await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync();
                failedTables.Clear();

                var productCategory = await clientProvider.AddProductCategoryAsync();
                var product = await clientProvider.AddProductAsync(productCategoryId: productCategory.ProductCategoryId);

                var s = await new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions()).SynchronizeAsync();

                Assert.Equal(2, s.TotalChangesUploadedToServer);
                Assert.Equal(1, s.TotalChangesAppliedOnServer);
                Assert.Equal(1, s.TotalChangesFailedToApplyOnServer);
                Assert.Equal(new[] { "Product" }, failedTables);
                Assert.NotNull(await this.serverProvider.GetProductCategoryAsync(productCategory.ProductCategoryId));
                Assert.Null(await this.serverProvider.GetProductAsync(product.ProductId));
            }
        }

        // ------------------------------------------------------------------------
        // Exception types seen by the client
        // ------------------------------------------------------------------------

        [Fact]
        public async Task Exception_ServerFailure_IsHttpSyncWebExceptionWithBadRequestStatus()
        {
            var serviceUri = this.StartServer(this.GetSetup(), NewServerOptions(),
                agent => agent.OnHttpGettingRequest((Action<HttpGettingRequestArgs>)(_ => throw new InvalidOperationException("server interceptor failure"))));

            foreach (var clientProvider in this.clientsProvider)
            {
                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());

                var exception = await Assert.ThrowsAsync<HttpSyncWebException>(() => agent.SynchronizeAsync());

                Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
                Assert.Equal(nameof(InvalidOperationException), exception.TypeName);
            }
        }

        [Fact]
        public async Task Exception_ServerUnreachable_IsHttpSyncWebExceptionWithoutStatus()
        {
            // Bind and release a port so nothing is listening on it.
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            foreach (var clientProvider in this.clientsProvider)
            {
                var orchestrator = new WebRemoteOrchestrator($"http://127.0.0.1:{port}/", syncPolicy: SyncPolicy.WaitAndRetry(0, TimeSpan.Zero));
                var agent = new SyncAgent(clientProvider, orchestrator, NewClientOptions());

                var exception = await Assert.ThrowsAsync<HttpSyncWebException>(() => agent.SynchronizeAsync());

                Assert.Equal(default, exception.StatusCode);
            }
        }

        [Fact]
        public async Task Exception_OutOfDate_HasOutOfDateExceptionInChain()
        {
            var serviceUri = this.StartServer(this.GetSetup(), NewServerOptions());

            foreach (var clientProvider in this.clientsProvider)
            {
                var (clientProviderType, clientDatabaseName) = HelperDatabase.GetDatabaseType(clientProvider);
                var agent = new SyncAgent(clientProvider, new WebRemoteOrchestrator(serviceUri), NewClientOptions());
                await agent.SynchronizeAsync();

                await new RemoteOrchestrator(this.serverProvider).DeleteMetadatasAsync();
                await HelperDatabase.ExecuteScriptAsync(clientProviderType, clientDatabaseName,
                    "Update scope_info_client set scope_last_server_sync_timestamp=-1");

                var exception = await Assert.ThrowsAnyAsync<SyncException>(() => agent.SynchronizeAsync());

                Assert.Contains(ExceptionChain(exception), e => e is OutOfDateException);
            }
        }
    }
}
