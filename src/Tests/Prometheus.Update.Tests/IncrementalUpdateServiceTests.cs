using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Prometheus.Services.Interfaces.Updates;
using Prometheus.Services.Updates;
using Prometheus.Update;

namespace Prometheus.Update.Tests;

public sealed class IncrementalUpdateServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prometheus-online-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task DownloadAsync_UsesDeltaOrFallsBackToFull(bool corruptBaseline, bool corruptDelta, bool timeoutDelta)
    {
        var fixture = await CreateFixtureAsync();
        if (corruptBaseline) await File.WriteAllTextAsync(Path.Combine(fixture.InstallRoot, "unchanged.dll"), "corrupt");
        if (corruptDelta) fixture.Assets[fixture.DeltaName][0] ^= 0xff;
        var requests = new List<string>();
        ProcessStartInfo? started = null;
        using var service = CreateService(fixture, request =>
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            requests.Add(name);
            if (timeoutDelta && name == fixture.DeltaName) throw new TaskCanceledException("timeout");
            return Respond(fixture, name);
        }, start => started = start);
        await service.CheckAsync(true);
        Assert.True(service.AvailableUpdate!.IsIncremental);

        await service.DownloadAsync();
        await service.InstallAsync();

        Assert.Contains(fixture.DeltaName, requests);
        Assert.Equal(corruptBaseline || corruptDelta || timeoutDelta, requests.Contains(fixture.FullName));
        Assert.Equal(!(corruptBaseline || corruptDelta || timeoutDelta), service.AvailableUpdate!.IsIncremental);
        Assert.NotNull(started);
        var plan = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(started.ArgumentList[2]), UpdateJsonContext.Default.UpdateApplyPlan)!;
        var manifest = await UpdatePackages.ReadDirectoryManifestAsync(plan.PreparedRoot!);
        await UpdatePackages.VerifyDirectoryAsync(plan.PreparedRoot!, manifest);
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(plan.PreparedRoot!, "changed.dll")));
        Assert.False(File.Exists(Path.Combine(plan.PreparedRoot!, "deleted.dll")));
    }

    [Fact]
    public async Task DownloadAsync_WhenUserCancelsDelta_DoesNotDownloadFullPackage()
    {
        var fixture = await CreateFixtureAsync();
        using var cancellation = new CancellationTokenSource();
        var requests = new List<string>();
        using var service = CreateService(fixture, request =>
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            requests.Add(name);
            if (name == fixture.DeltaName)
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
            return Respond(fixture, name);
        });
        await service.CheckAsync(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DownloadAsync(cancellation.Token));
        Assert.DoesNotContain(fixture.FullName, requests);
        Assert.Equal(UpdateState.Available, service.State);
    }

    [Fact]
    public async Task DownloadAsync_WithoutMatchingDelta_UsesFullPackage()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Release.Assets.RemoveAll(asset => asset.Name.Contains(".delta.zip", StringComparison.Ordinal));
        var requests = new List<string>();
        using var service = CreateService(fixture, request =>
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            requests.Add(name);
            return Respond(fixture, name);
        });
        await service.CheckAsync(true);
        Assert.False(service.AvailableUpdate!.IsIncremental);
        await service.DownloadAsync();
        Assert.Contains(fixture.FullName, requests);
        Assert.DoesNotContain(fixture.DeltaName, requests);
        Assert.Equal(UpdateState.ReadyToInstall, service.State);
    }

    [Fact]
    public async Task CheckAsync_WhenHttpTimesOut_ReportsFailureInsteadOfRethrowing()
    {
        var fixture = await CreateFixtureAsync();
        using var service = CreateService(fixture, _ => throw new TaskCanceledException("timeout"));
        Assert.Null(await service.CheckAsync(true));
        Assert.Equal(UpdateState.Failed, service.State);
        Assert.NotNull(service.ErrorMessage);
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("delta")]
    [InlineData("checksum")]
    [InlineData("full")]
    public async Task OnlineUpdate_WhenResponseBodyStalls_TimesOutOrFallsBack(string phase)
    {
        var fixture = await CreateFixtureAsync();
        if (phase == "full")
        {
            fixture.Release.Assets.RemoveAll(asset => asset.Name.Contains(".delta.zip", StringComparison.Ordinal));
        }
        var stalledAsset = phase switch
        {
            "latest" => "latest",
            "checksum" => fixture.DeltaName + ".sha256",
            "full" => fixture.FullName,
            _ => fixture.DeltaName
        };
        var requests = new List<string>();
        using var service = CreateService(fixture, request =>
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            requests.Add(name);
            return name == stalledAsset
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) }
                : Respond(fixture, name);
        }, timeout: TimeSpan.FromMilliseconds(100));

        if (phase == "latest")
        {
            Assert.Null(await service.CheckAsync(true).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(UpdateState.Failed, service.State);
            Assert.Equal("Update.Error.Timeout", service.ErrorMessage);
            return;
        }

        await service.CheckAsync(true);
        if (phase == "full")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.DownloadAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(UpdateState.Failed, service.State);
            Assert.Equal("Update.Error.Timeout", service.ErrorMessage);
            return;
        }
        await service.DownloadAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(fixture.FullName, requests);
        Assert.False(service.AvailableUpdate!.IsIncremental);
        Assert.Equal(UpdateState.ReadyToInstall, service.State);
    }

    [Fact]
    public async Task MsiInstall_DownloadsInstallerAndStartsMajorUpgradeInsteadOfZipUpdater()
    {
        var fixture = await CreateFixtureAsync();
        var msiName = "Prometheus-2.0.0-win-x64.msi";
        AddAsset(fixture, msiName, [1, 2, 3, 4]);
        ProcessStartInfo? started = null;
        using var service = CreateService(fixture,
            request => Respond(fixture, Path.GetFileName(request.RequestUri!.AbsolutePath)),
            start => started = start, true);
        await service.CheckAsync(true);
        Assert.True(service.AvailableUpdate!.IsMsi);
        Assert.False(service.AvailableUpdate.IsIncremental);
        await service.DownloadAsync();
        await service.InstallAsync();
        Assert.Contains("Prometheus.Updater-", started!.FileName);
        var plan = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(started.ArgumentList[2]),
            UpdateJsonContext.Default.UpdateApplyPlan)!;
        Assert.True(plan.IsMsi);
        Assert.EndsWith(msiName, plan.PackagePath);
        Assert.Null(plan.PreparedRoot);
        Assert.Empty(Directory.GetDirectories(_root, "*.update-staging-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadAsync_WhenInstallContainsUserData_RejectsOnlineInstall(bool msi)
    {
        var fixture = await CreateFixtureAsync();
        AddAsset(fixture, "Prometheus-2.0.0-win-x64.msi", [1, 2, 3]);
        using var service = new UpdateService(new UpdateServiceOptions
        {
            CurrentVersion = "1.0.0",
            GitHubOwner = "owner",
            GitHubRepository = "repo",
            InstallRoot = fixture.InstallRoot,
            LocalDataRoot = Path.Combine(fixture.InstallRoot, "user-data"),
            IsMsiInstall = msi
        }, new HttpClient(new Handler(request => Respond(fixture, Path.GetFileName(request.RequestUri!.AbsolutePath)))));
        await service.CheckAsync(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync());
        Assert.Equal(UpdateState.Failed, service.State);
        Assert.True(Directory.Exists(fixture.InstallRoot));
    }

    [Fact]
    public async Task InstallAsync_WhenStartingUpdaterFailed_CanRetryWithoutRedownloading()
    {
        var fixture = await CreateFixtureAsync();
        var calls = 0;
        using var service = CreateService(fixture,
            request => Respond(fixture, Path.GetFileName(request.RequestUri!.AbsolutePath)),
            _ => { if (++calls == 1) throw new IOException("locked"); });
        await service.CheckAsync(true);
        await service.DownloadAsync();
        await Assert.ThrowsAsync<IOException>(() => service.InstallAsync());
        await service.InstallAsync();
        Assert.Equal(2, calls);
        Assert.Equal(UpdateState.Installing, service.State);
    }

    [Fact]
    public async Task DownloadAsync_WhenDesktopVersionDoesNotMatchRelease_RejectsBeforeRestart()
    {
        var fixture = await CreateFixtureAsync();
        var requests = new List<string>();
        var launches = 0;
        using var service = new UpdateService(new UpdateServiceOptions
        {
            CurrentVersion = "1.0.0",
            GitHubOwner = "owner",
            GitHubRepository = "repo",
            InstallRoot = fixture.InstallRoot,
            LocalDataRoot = Path.Combine(_root, "data")
        }, new HttpClient(new Handler(request =>
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            requests.Add(name);
            return Respond(fixture, name);
        })), _ => launches++);
        await service.CheckAsync(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync());
        Assert.Contains(fixture.FullName, requests);
        Assert.Equal(UpdateState.Failed, service.State);
        Assert.Equal(0, launches);
        Assert.Empty(Directory.GetDirectories(_root, "*.update-staging-*"));
    }

    [Fact]
    public async Task AutomaticCheck_WhenPackageIsPrepared_DoesNotInvalidateReadyUpdate()
    {
        var fixture = await CreateFixtureAsync();
        using var service = CreateService(fixture,
            request => Respond(fixture, Path.GetFileName(request.RequestUri!.AbsolutePath)));
        await service.CheckAsync(true);
        await service.DownloadAsync();
        await service.CheckAsync(false);
        Assert.Equal(UpdateState.ReadyToInstall, service.State);
    }

    [Fact]
    public async Task DownloadAsync_WhenCancelledDuringVerification_ReusesDownloadedBytesOnRetry()
    {
        var fixture = await CreateFixtureAsync();
        using var cancellation = new CancellationTokenSource();
        var deltaDownloads = 0;
        using var service = CreateService(fixture, request =>
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            if (name == fixture.DeltaName) deltaDownloads++;
            return Respond(fixture, name);
        });
        await service.CheckAsync(true);
        void CancelVerification(object? sender, UpdateStateChangedEventArgs args)
        {
            if (args.State == UpdateState.Verifying) cancellation.Cancel();
        }
        service.StateChanged += CancelVerification;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DownloadAsync(cancellation.Token));
        service.StateChanged -= CancelVerification;
        Assert.True(File.Exists(Path.Combine(_root, "data", "Updates", "2.0.0", fixture.DeltaName)));
        await service.DownloadAsync();
        Assert.Equal(1, deltaDownloads);
        Assert.Equal(UpdateState.ReadyToInstall, service.State);
    }

    private async Task<Fixture> CreateFixtureAsync()
    {
        var old = Path.Combine(_root, "install");
        var target = Path.Combine(_root, "target");
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(target);
        var unchanged = RandomNumberGenerator.GetBytes(32768);
        foreach (var directory in new[] { old, target })
        {
            await File.WriteAllBytesAsync(Path.Combine(directory, "unchanged.dll"), unchanged);
            await File.WriteAllBytesAsync(Path.Combine(directory, UpdateProtocol.DesktopExecutableName), [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(directory, UpdateProtocol.UpdaterExecutableName), [4, 5, 6]);
        }
        await File.WriteAllTextAsync(Path.Combine(old, "changed.dll"), "old");
        await File.WriteAllTextAsync(Path.Combine(old, "deleted.dll"), "delete");
        await File.WriteAllTextAsync(Path.Combine(target, "changed.dll"), "new");
        var fullName = "Prometheus-2.0.0-win-x64.zip";
        var deltaName = "Prometheus-1.0.0-to-2.0.0-win-x64.delta.zip";
        await UpdatePackages.CreateFullAsync(target, "2.0.0", Path.Combine(_root, fullName));
        await UpdatePackages.CreateDeltaAsync(old, "1.0.0", target, "2.0.0", Path.Combine(_root, deltaName));
        var fixture = new Fixture(old, fullName, deltaName);
        AddAsset(fixture, fullName, await File.ReadAllBytesAsync(Path.Combine(_root, fullName)));
        AddAsset(fixture, deltaName, await File.ReadAllBytesAsync(Path.Combine(_root, deltaName)));
        return fixture;
    }

    private static void AddAsset(Fixture fixture, string name, byte[] bytes)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        fixture.Assets[name] = bytes;
        fixture.Assets[name + ".sha256"] = Encoding.ASCII.GetBytes($"{hash}  {name}");
        foreach (var assetName in new[] { name, name + ".sha256" })
        {
            fixture.Release.Assets.Add(new GitHubReleaseAsset
            {
                Name = assetName,
                Size = fixture.Assets[assetName].Length,
                Digest = assetName == name ? "sha256:" + hash : null,
                BrowserDownloadUrl = new Uri($"https://github.com/owner/repo/releases/download/v2.0.0/{assetName}")
            });
        }
    }

    private UpdateService CreateService(Fixture fixture, Func<HttpRequestMessage, HttpResponseMessage> response,
        Action<ProcessStartInfo>? start = null, bool msi = false, TimeSpan? timeout = null) =>
        new(new UpdateServiceOptions
        {
            CurrentVersion = "1.0.0",
            GitHubOwner = "owner",
            GitHubRepository = "repo",
            InstallRoot = fixture.InstallRoot,
            LocalDataRoot = Path.Combine(_root, "data"),
            IsMsiInstall = msi
        }, new HttpClient(new Handler(response)) { Timeout = timeout ?? TimeSpan.FromSeconds(100) }, start,
            validateDesktopVersion: (_, _) => true);

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private static HttpResponseMessage Respond(Fixture fixture, string name) => new(HttpStatusCode.OK)
    {
        Content = name == "latest"
            ? new StringContent(JsonSerializer.Serialize(fixture.Release, UpdateJsonContext.Default.GitHubRelease))
            : new ByteArrayContent(fixture.Assets[name])
    };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(response(request));
    }

    private sealed class Fixture(string installRoot, string fullName, string deltaName)
    {
        public string InstallRoot { get; } = installRoot;
        public string FullName { get; } = fullName;
        public string DeltaName { get; } = deltaName;
        public GitHubRelease Release { get; } = new() { TagName = "v2.0.0" };
        public Dictionary<string, byte[]> Assets { get; } = new();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
