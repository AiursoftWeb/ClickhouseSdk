using System.Net;
using System.Net.Sockets;
using System.Text;
using Aiursoft.ClickhouseLoggerProvider;
using Aiursoft.ClickhouseSdk.Abstractions;
using ClickHouse.Client.ADO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aiursoft.ClickhouseSdk.Tests;

[TestClass]
public class ClickhouseSdkUnitTests
{
    private sealed class FakeClickhouseServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Func<string, (HttpStatusCode Status, byte[] Body)> _handler;

        public int Port { get; }
        public List<string> Queries { get; } = [];

        private static byte[] BuildVersionResponse(string query)
        {
            if (query.Contains("RowBinaryWithNamesAndTypes", StringComparison.OrdinalIgnoreCase))
            {
                using var ms = new MemoryStream();
                void WriteStr(string s)
                {
                    var b = Encoding.UTF8.GetBytes(s);
                    ms.WriteByte((byte)b.Length);
                    ms.Write(b);
                }

                ms.WriteByte(2);
                WriteStr("version()");
                WriteStr("timezone()");
                WriteStr("String");
                WriteStr("String");
                WriteStr("24.8.1.1");
                WriteStr("UTC");
                return ms.ToArray();
            }

            return Encoding.UTF8.GetBytes("24.8.1.1\tUTC\n");
        }

        public FakeClickhouseServer(Func<string, (HttpStatusCode Status, byte[] Body)>? handler = null)
        {
            _handler = handler ?? (query =>
                query.Contains("version()", StringComparison.OrdinalIgnoreCase)
                    ? (HttpStatusCode.OK, BuildVersionResponse(query))
                    : (HttpStatusCode.OK, []));
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            Port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch
                {
                    break;
                }

                try
                {
                    Stream inputStream = ctx.Request.InputStream;
                    if (string.Equals(ctx.Request.Headers["Content-Encoding"], "gzip", StringComparison.OrdinalIgnoreCase))
                    {
                        inputStream = new System.IO.Compression.GZipStream(inputStream, System.IO.Compression.CompressionMode.Decompress);
                    }

                    using var reader = new StreamReader(inputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync();
                    var query = ctx.Request.QueryString["query"] is { Length: > 0 } qs
                        ? (body.Length > 0 ? $"{qs}\n{body}" : qs)
                        : body;
                    lock (Queries)
                    {
                        Queries.Add(query);
                    }

                    var (status, payload) = _handler(query);
                    ctx.Response.StatusCode = (int)status;
                    ctx.Response.Headers["X-ClickHouse-Server-Display-Name"] = "fake-ch";
                    ctx.Response.Headers["X-ClickHouse-Timezone"] = "UTC";
                    ctx.Response.ContentLength64 = payload.Length;
                    if (payload.Length > 0)
                    {
                        await ctx.Response.OutputStream.WriteAsync(payload);
                    }
                }
                finally
                {
                    ctx.Response.Close();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            _listener.Close();
            try
            {
                await _loop;
            }
            catch
            {
                // Ignore shutdown race.
            }

            _cts.Dispose();
        }
    }

    private sealed class SampleEntity
    {
        public DateTime EventTime { get; init; }
        public string Name { get; init; } = string.Empty;
        public int Count { get; init; }
    }

    private sealed class TestClickhouseDbContext(ClickhouseOptions options) : ClickhouseDbContext(options)
    {
        public ClickhouseSet<SampleEntity> Items { get; } = new(
            () => throw new InvalidOperationException("Not used"),
            "SampleItems",
            e => [e.EventTime, e.Name, e.Count]);

        public override Task SaveChangesAsync() => Items.SaveChangesAsync();
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private enum SampleEnum
    {
        Alpha = 1,
        Beta = 2
    }

    [TestMethod]
    public void TypeMapperMapsAllSupportedTypesAndDefaultsToString()
    {
        Assert.AreEqual("String", ClickhouseTypeMapper.MapClrTypeToChType(typeof(string)));
        Assert.AreEqual("Int32", ClickhouseTypeMapper.MapClrTypeToChType(typeof(int)));
        Assert.AreEqual("UInt32", ClickhouseTypeMapper.MapClrTypeToChType(typeof(uint)));
        Assert.AreEqual("Int64", ClickhouseTypeMapper.MapClrTypeToChType(typeof(long)));
        Assert.AreEqual("UInt64", ClickhouseTypeMapper.MapClrTypeToChType(typeof(ulong)));
        Assert.AreEqual("Float32", ClickhouseTypeMapper.MapClrTypeToChType(typeof(float)));
        Assert.AreEqual("Float64", ClickhouseTypeMapper.MapClrTypeToChType(typeof(double)));
        Assert.AreEqual("UInt8", ClickhouseTypeMapper.MapClrTypeToChType(typeof(bool)));
        Assert.AreEqual("DateTime", ClickhouseTypeMapper.MapClrTypeToChType(typeof(DateTime)));
        Assert.AreEqual("UUID", ClickhouseTypeMapper.MapClrTypeToChType(typeof(Guid)));
        Assert.AreEqual("String", ClickhouseTypeMapper.MapClrTypeToChType(typeof(decimal)));
    }

    [TestMethod]
    public void IdentifierQuoteValidatesAndQuotesIdentifiers()
    {
        Assert.AreEqual("`Events`", ClickhouseIdentifier.Quote("Events"));
        Assert.AreEqual("`my_db`.`my_table_1`", ClickhouseIdentifier.Quote("my_db.my_table_1"));
        Assert.ThrowsExactly<ArgumentException>(() => ClickhouseIdentifier.Quote(""));
        Assert.ThrowsExactly<ArgumentException>(() => ClickhouseIdentifier.Quote("   "));
        Assert.ThrowsExactly<ArgumentException>(() => ClickhouseIdentifier.Quote("bad;drop table x"));
        Assert.ThrowsExactly<ArgumentException>(() => ClickhouseIdentifier.Quote("1startsWithDigit"));
    }

    [TestMethod]
    public void ConnectionUtilityExtractsDatabaseAndBuildsInitConnectionString()
    {
        const string conn = "Host=127.0.0.1;Port=8123;Database=AppLogs;Username=default";
        Assert.AreEqual("AppLogs", ClickhouseConnectionUtility.GetDatabaseName(conn));
        var init = ClickhouseConnectionUtility.GetInitConnectionString(conn);
        Assert.AreEqual("default", ClickhouseConnectionUtility.GetDatabaseName(init));
        Assert.IsTrue(init.Contains("host=127.0.0.1", StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual("default", ClickhouseConnectionUtility.GetDatabaseName("Host=localhost;Port=8123"));
    }

    [TestMethod]
    public void ConvertScalarResultAndAddParametersHandleEdgeCases()
    {
        Assert.AreEqual(0, ClickhouseDbContext.ConvertScalarResult<int>(null));
        Assert.IsNull(ClickhouseDbContext.ConvertScalarResult<int?>(DBNull.Value));
        Assert.AreEqual(42, ClickhouseDbContext.ConvertScalarResult<int?>(42L));
        Assert.AreEqual(SampleEnum.Beta, ClickhouseDbContext.ConvertScalarResult<SampleEnum>("Beta"));
        Assert.AreEqual(SampleEnum.Alpha, ClickhouseDbContext.ConvertScalarResult<SampleEnum>(1));
        Assert.AreEqual("hello", ClickhouseDbContext.ConvertScalarResult<string>("hello"));

        using var conn = new ClickHouseConnection("Host=127.0.0.1;Port=8123");
        using var cmd = conn.CreateCommand();
        ClickhouseDbContext.AddParameters(cmd, null);
        Assert.AreEqual(0, cmd.Parameters.Count);

        ClickhouseDbContext.AddParameters(cmd, new Dictionary<string, object?>
        {
            ["p1"] = "val",
            ["p2"] = null
        });
        Assert.AreEqual(2, cmd.Parameters.Count);
        Assert.AreEqual("val", cmd.Parameters["p1"].Value);
        Assert.AreEqual(DBNull.Value, cmd.Parameters["p2"].Value);
    }

    [TestMethod]
    public async Task DisabledDbContextThrowsOnQueriesAndDisposesCleanly()
    {
        var opts = new ClickhouseOptions { Enabled = false, ConnectionString = "Host=127.0.0.1;Port=1" };
        await using (var ctx = new TestClickhouseDbContext(opts))
        {
            Assert.IsFalse(ctx.Enabled);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ctx.ExecuteScalarAsync<int>("SELECT 1"));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ctx.QueryAsync("SELECT 1", r => r.GetInt32(0)));
        }

        using var syncCtx = new TestClickhouseDbContext(opts);
        Assert.IsFalse(syncCtx.Enabled);
    }

    [TestMethod]
    public async Task ClickhouseSetHandlesEmptyAndMapperColumnMismatch()
    {
        var factoryCalled = false;
        var emptySet = new ClickhouseSet<SampleEntity>(
            () =>
            {
                factoryCalled = true;
                throw new InvalidOperationException();
            },
            "SampleItems",
            e => [e.EventTime, e.Name, e.Count]);

        await emptySet.SaveChangesAsync();
        Assert.IsFalse(factoryCalled);

        var badMapperSet = new ClickhouseSet<SampleEntity>(
            () => throw new InvalidOperationException(),
            "SampleItems",
            e => [e.Name]); // Wrong column count: 1 instead of 3

        badMapperSet.Add(new SampleEntity { EventTime = DateTime.UtcNow, Name = "a", Count = 1 });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => badMapperSet.SaveChangesAsync());
    }

    [TestMethod]
    public async Task InitClickhouseTableAsyncCoversEnabledDisabledTtlAndErrorPaths()
    {
        await using var server = new FakeClickhouseServer();
        var connStr = $"Host=127.0.0.1;Port={server.Port};Database=TestLogs;Username=default;Password=;Compression=false";

        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<ClickhouseOptions>(o =>
        {
            o.Enabled = true;
            o.ConnectionString = connStr;
            o.RetentionDays = 30;
        });
        await using var provider = services.BuildServiceProvider();

        // 1. Disabled options -> no queries executed
        await provider.InitClickhouseTableAsync<SampleEntity>(
            "MyTable",
            "EventTime",
            new ClickhouseOptions { Enabled = false, ConnectionString = connStr });
        Assert.HasCount(0, server.Queries);

        // 2. Enabled with TTL -> CREATE DATABASE + CREATE TABLE + 3 ALTER ADD COLUMN + MODIFY TTL
        await provider.InitClickhouseTableAsync<SampleEntity>("MyTable", "EventTime", ttlColumn: "EventTime");
        Assert.IsTrue(server.Queries.Any(q => q.Contains("CREATE DATABASE IF NOT EXISTS `TestLogs`")));
        Assert.IsTrue(server.Queries.Any(q => q.Contains("CREATE TABLE IF NOT EXISTS `MyTable`")));
        Assert.IsTrue(server.Queries.Any(q => q.Contains("ALTER TABLE `MyTable` ADD COLUMN IF NOT EXISTS `Count` Int32")));
        Assert.IsTrue(server.Queries.Any(q => q.Contains("MODIFY TTL `EventTime` + INTERVAL 30 DAY")));

        // 3. Enabled without ttlColumn & with RetentionDays = 0 -> skips MODIFY TTL
        server.Queries.Clear();
        await provider.InitClickhouseTableAsync<SampleEntity>("NoTtlTable", "EventTime", ttlColumn: null);
        Assert.IsFalse(server.Queries.Any(q => q.Contains("MODIFY TTL")));

        server.Queries.Clear();
        await provider.InitClickhouseTableAsync<SampleEntity>(
            "ZeroRetTable",
            "EventTime",
            new ClickhouseOptions { Enabled = true, ConnectionString = connStr, RetentionDays = 0 },
            ttlColumn: "EventTime");
        Assert.IsFalse(server.Queries.Any(q => q.Contains("MODIFY TTL")));

        // 4. Server failure is caught and logged gracefully without throwing
        await using var failingServer = new FakeClickhouseServer(_ => (HttpStatusCode.InternalServerError, Encoding.UTF8.GetBytes("boom")));
        await provider.InitClickhouseTableAsync<SampleEntity>(
            "FailTable",
            "EventTime",
            new ClickhouseOptions { Enabled = true, ConnectionString = $"Host=127.0.0.1;Port={failingServer.Port};Database=TestLogs;Compression=false" });
    }

    [TestMethod]
    public async Task ClickhouseLoggerProviderAndExtensionsCoverRegistrationLoggingAndDisposal()
    {
        await using var server = new FakeClickhouseServer();
        var connStr = $"Host=127.0.0.1;Port={server.Port};Database=LogDb;Username=default;Password=;Compression=false";

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddClickhouse(options =>
            {
                options.Enabled = false;
                options.ConnectionString = connStr;
                options.TableName = "AppLogs";
                options.RetentionDays = 14;
            });
        });

        await using var provider = services.BuildServiceProvider();
        await provider.InitLoggingTableAsync();
        Assert.HasCount(0, server.Queries);

        var loggingDb = provider.GetRequiredService<LoggingDbContext>();
        var loggerProvider = provider.GetServices<ILoggerProvider>().OfType<Aiursoft.ClickhouseLoggerProvider.ClickhouseLoggerProvider>().Single();
        var logger1 = loggerProvider.CreateLogger("CatA");
        var logger2 = loggerProvider.CreateLogger("CatA");
        Assert.AreSame(logger1, logger2);
        Assert.IsNull(logger1.BeginScope("scope"));
        Assert.IsFalse(logger1.IsEnabled(LogLevel.Information));

        // Disabled logger ignores log calls; disabled SaveChangesAsync is a no-op.
        logger1.LogInformation("ignored message");
        await loggingDb.SaveChangesAsync();

        // Enabled logger buffers entries with exception details.
        var enabledMonitor = new StaticOptionsMonitor<ClickhouseLoggingOptions>(new ClickhouseLoggingOptions
        {
            Enabled = true,
            ConnectionString = connStr,
            TableName = "AppLogs",
            RetentionDays = 7
        });
        await using var enabledDb = new LoggingDbContext(enabledMonitor);
        var enabledLogger = new ClickhouseLogger("MyCategory", enabledDb);
        Assert.IsTrue(enabledLogger.IsEnabled(LogLevel.Warning));
        enabledLogger.Log(LogLevel.Error, new EventId(1), "state", new InvalidOperationException("oops"), (s, _) => $"msg:{s}");
        // Verify LogEntry property getters/setters work cleanly.
        var entry = new LogEntry
        {
            EventTime = DateTime.UtcNow,
            LogLevel = (int)LogLevel.Error,
            Category = "MyCategory",
            Message = "hello",
            Exception = "ex"
        };
        Assert.AreEqual("MyCategory", entry.Category);
        Assert.AreEqual("hello", entry.Message);
        Assert.AreEqual("ex", entry.Exception);
        Assert.AreEqual((int)LogLevel.Error, entry.LogLevel);
    }

    [TestMethod]
    public async Task ExecuteScalarAndQueryAsyncWorkAgainstLocalClickhouseHttpEndpoint()
    {
        // Build a minimal ClickHouse RowBinaryWithNamesAndTypes response for 1 Int32 column named "c" with 1 row = 7.
        byte[] BuildInt32RowBinary(int value)
        {
            using var ms = new MemoryStream();
            void WriteStr(string s)
            {
                var b = Encoding.UTF8.GetBytes(s);
                ms.WriteByte((byte)b.Length);
                ms.Write(b);
            }

            ms.WriteByte(1); // 1 column
            WriteStr("c"); // column name
            WriteStr("Int32"); // column type
            ms.Write(BitConverter.GetBytes(value)); // row 1 value
            return ms.ToArray();
        }

        await using var server = new FakeClickhouseServer(query =>
        {
            if (query.Contains("version()", StringComparison.OrdinalIgnoreCase))
            {
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes("24.8.1.1\tUTC\n"));
            }

            if (query.Contains("SELECT 7", StringComparison.OrdinalIgnoreCase))
            {
                return (HttpStatusCode.OK, BuildInt32RowBinary(7));
            }

            return (HttpStatusCode.OK, []);
        });

        var opts = new ClickhouseOptions
        {
            Enabled = true,
            ConnectionString = $"Host=127.0.0.1;Port={server.Port};Database=default;Username=default;Password=;Compression=false"
        };
        var monitor = new StaticOptionsMonitor<ClickhouseOptions>(opts);
        await using var db = new MonitorBackedDbContext(monitor);
        Assert.IsTrue(db.Enabled);

        var scalar = await db.ExecuteScalarAsync<int>("SELECT 7", new Dictionary<string, object?> { ["k"] = 1 });
        Assert.AreEqual(7, scalar);

        var rows = await db.QueryAsync("SELECT 7", reader => reader.GetInt32(0));
        Assert.HasCount(1, rows);
        Assert.AreEqual(7, rows[0]);
    }

    private sealed class MonitorBackedDbContext(IOptionsMonitor<ClickhouseOptions> monitor) : ClickhouseDbContext(monitor)
    {
        public override Task SaveChangesAsync() => Task.CompletedTask;
    }

    private static byte[] BuildLogEntrySchemaHeader()
    {
        using var ms = new MemoryStream();
        void WriteStr(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            ms.WriteByte((byte)b.Length);
            ms.Write(b);
        }

        (string Name, string Type)[] cols =
        [
            ("EventTime", "DateTime"),
            ("LogLevel", "Int32"),
            ("Category", "String"),
            ("Message", "String"),
            ("Exception", "String")
        ];
        ms.WriteByte((byte)cols.Length);
        foreach (var (name, _) in cols) WriteStr(name);
        foreach (var (_, type) in cols) WriteStr(type);
        return ms.ToArray();
    }

    [TestMethod]
    public void ClickhouseLoggerProviderDisposeDoesNotThrowWhenClickhouseIsUnreachable()
    {
        // Pick an unused loopback port so ClickHouse connection fails immediately.
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var closedPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        var monitor = new StaticOptionsMonitor<ClickhouseLoggingOptions>(new ClickhouseLoggingOptions
        {
            Enabled = true,
            ConnectionString = $"Host=127.0.0.1;Port={closedPort};Database=default;Username=default;Password=;Compression=false",
            TableName = "AppLogs"
        });
        var db = new LoggingDbContext(monitor);
        var provider = new ClickhouseLoggerProvider.ClickhouseLoggerProvider(db);
        var logger = provider.CreateLogger("Startup");
        logger.LogCritical(new InvalidOperationException("migration failed"), "Update database failed");

        // Dispose must not throw or mask an original exception when ClickHouse is unreachable.
        provider.Dispose();
        // Second Dispose must be a safe no-op.
        provider.Dispose();
    }

    [TestMethod]
    public async Task ClickhouseLoggerProviderFlushesLoggedExceptionOnUnhandledExceptionWithoutDuplicating()
    {
        var receivedInserts = new List<string>();
        await using var server = new FakeClickhouseServer(query =>
        {
            if (query.Contains("version()", StringComparison.OrdinalIgnoreCase))
            {
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes("24.8.1.1\tUTC\n"));
            }

            if (query.Contains("WHERE 1=0", StringComparison.OrdinalIgnoreCase))
            {
                return (HttpStatusCode.OK, BuildLogEntrySchemaHeader());
            }

            if (query.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase))
            {
                lock (receivedInserts)
                {
                    receivedInserts.Add(query);
                }
            }

            return (HttpStatusCode.OK, []);
        });

        var monitor = new StaticOptionsMonitor<ClickhouseLoggingOptions>(new ClickhouseLoggingOptions
        {
            Enabled = true,
            ConnectionString = $"Host=127.0.0.1;Port={server.Port};Database=default;Username=default;Password=;Compression=false",
            TableName = "AppLogs"
        });
        var db = new LoggingDbContext(monitor);
        using var provider = new ClickhouseLoggerProvider.ClickhouseLoggerProvider(db);
        var logger = provider.CreateLogger("DbTools");

        var ex = new InvalidOperationException("Duplicate column name 'CommerceOrderId'");
        logger.LogCritical(ex, "Update database with context TemplateDbContext failed");

        // Trigger unhandled exception flush for the same exception instance.
        provider.HandleUnhandledException(ex, isTerminating: true);

        Assert.HasCount(1, receivedInserts);
        Assert.Contains("Update database with context TemplateDbContext failed", receivedInserts[0]);
        Assert.Contains("Duplicate column name 'CommerceOrderId'", receivedInserts[0]);
        Assert.DoesNotContain("AppDomain.UnhandledException", receivedInserts[0]);
    }

    [TestMethod]
    public async Task ClickhouseLoggerProviderRecordsAndFlushesUnloggedExceptionOnUnhandledException()
    {
        var receivedInserts = new List<string>();
        await using var server = new FakeClickhouseServer(query =>
        {
            if (query.Contains("version()", StringComparison.OrdinalIgnoreCase))
            {
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes("24.8.1.1\tUTC\n"));
            }

            if (query.Contains("WHERE 1=0", StringComparison.OrdinalIgnoreCase))
            {
                return (HttpStatusCode.OK, BuildLogEntrySchemaHeader());
            }

            if (query.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase))
            {
                lock (receivedInserts)
                {
                    receivedInserts.Add(query);
                }
            }

            return (HttpStatusCode.OK, []);
        });

        var monitor = new StaticOptionsMonitor<ClickhouseLoggingOptions>(new ClickhouseLoggingOptions
        {
            Enabled = true,
            ConnectionString = $"Host=127.0.0.1;Port={server.Port};Database=default;Username=default;Password=;Compression=false",
            TableName = "AppLogs"
        });
        var db = new LoggingDbContext(monitor);
        using var provider = new ClickhouseLoggerProvider.ClickhouseLoggerProvider(db);

        // Exception thrown without any prior ILogger call (e.g., SeedAsync crash).
        var ex = new InvalidOperationException("SeedAsync failed unexpectedly");
        provider.HandleUnhandledException(ex, isTerminating: true);

        Assert.HasCount(1, receivedInserts);
        Assert.Contains("AppDomain.UnhandledException", receivedInserts[0]);
        Assert.Contains("SeedAsync failed unexpectedly", receivedInserts[0]);
    }

    [TestMethod]
    public async Task ClickhouseLoggerProviderIgnoresUnhandledExceptionAfterDispose()
    {
        var insertCount = 0;
        await using var server = new FakeClickhouseServer(query =>
        {
            if (query.Contains("version()", StringComparison.OrdinalIgnoreCase))
            {
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes("24.8.1.1\tUTC\n"));
            }

            if (query.Contains("WHERE 1=0", StringComparison.OrdinalIgnoreCase))
            {
                return (HttpStatusCode.OK, BuildLogEntrySchemaHeader());
            }

            if (query.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref insertCount);
            }

            return (HttpStatusCode.OK, []);
        });

        var monitor = new StaticOptionsMonitor<ClickhouseLoggingOptions>(new ClickhouseLoggingOptions
        {
            Enabled = true,
            ConnectionString = $"Host=127.0.0.1;Port={server.Port};Database=default;Username=default;Password=;Compression=false",
            TableName = "AppLogs"
        });
        var db = new LoggingDbContext(monitor);
        var provider = new ClickhouseLoggerProvider.ClickhouseLoggerProvider(db);
        provider.Dispose();

        provider.HandleUnhandledException(new InvalidOperationException("after dispose"), isTerminating: true);
        Assert.AreEqual(0, insertCount);
    }
}
