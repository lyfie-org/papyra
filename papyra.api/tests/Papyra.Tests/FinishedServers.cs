using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Papyra.Tests;

internal static class FinishedServers
{
    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [ModuleInitializer]
    internal static void Use()
    {
        Environment.SetEnvironmentVariable("Logging__LogLevel__Microsoft.EntityFrameworkCore", "Warning");
        DiagnosticListener.AllListeners.Subscribe(new Listeners());
    }

    private sealed class Listeners : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.Extensions.Hosting") value.Subscribe(new Hosts());
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private sealed class Hosts : IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == "HostBuilding" && value.Value is IHostBuilder building)
                building.ConfigureServices(s => s.ConfigureHttpClientDefaults(c => c.SetHandlerLifetime(Timeout.InfiniteTimeSpan)));
            if (value.Key != "HostBuilt" || value.Value is not IHost host || Current() is not { } listener) return;
            host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(() =>
            {
                StopRateLimiters(host.Services.GetRequiredService<IServer>());
                Empty(listener);
            });
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private static object? Current()
    {
        var type = typeof(WebApplicationFactory<Program>).Assembly
            .GetType("Microsoft.Extensions.Hosting.HostFactoryResolver+HostingListener");
        var local = type?.GetField("_currentListener", Any)?.GetValue(null);
        return local?.GetType().GetProperty("Value")?.GetValue(local);
    }

    private static void StopRateLimiters(object server)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var next = new Queue<object>([server]);
        while (next.TryDequeue(out var at))
        {
            if (!seen.Add(at)) continue;
            var limits = at.GetType().Name == "RateLimitingMiddleware";
            foreach (var field in FieldsOf(at.GetType()))
            {
                var value = field.GetValue(at);
                if (limits && value is PartitionedRateLimiter<HttpContext> limiter) limiter.Dispose();
                else if (value is Delegate { Target: { } target }) next.Enqueue(target);
                else if (value is not null && LeadsToMiddleware(value.GetType())) next.Enqueue(value);
            }
        }
    }

    private static IEnumerable<FieldInfo> FieldsOf(Type? type)
    {
        for (; type is not null; type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                yield return field;
    }

    private static bool LeadsToMiddleware(Type type) =>
        type.Name.Contains("DisplayClass") || type.Name.EndsWith("Middleware")
        || type.Name.StartsWith("ApplicationWrapper") || type.Name == "HostingApplication" || type.Name == "ReflectionMiddlewareBinder";

    private static void Empty(object listener)
    {
        foreach (var field in listener.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
            if (typeof(Delegate).IsAssignableFrom(field.FieldType)) field.SetValue(listener, null);
            else if (field.FieldType == typeof(TaskCompletionSource<object>)) field.SetValue(listener, new TaskCompletionSource<object>());
    }
}

public sealed class FinishedServersTests
{
    [Fact]
    public async Task AServerThatStopped_IsNotKeptInMemory()
    {
        var server = await RunOneAsync();
        for (var i = 0; i < 50 && server.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(100);
        }
        Assert.False(server.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RunOneAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "papyra-finished-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("Papyra:DataDir", dir);
        });
        try
        {
            using var client = factory.CreateClient();
            (await client.GetAsync("/health")).EnsureSuccessStatusCode();
            return new WeakReference(factory.Services.GetRequiredService<Papyra.Api.Storage.SearchIndexService>());
        }
        finally
        {
            await factory.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
