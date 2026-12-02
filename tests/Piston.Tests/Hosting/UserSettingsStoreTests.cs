// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json.Nodes;
using Piston.Hosting.Configuration;
using Piston.Hosting.Protocol;
using Piston.Protocol.JsonRpc;
using Piston.Protocol.Messages;
using Xunit;

namespace Piston.Tests.Hosting;

public sealed class UserSettingsStoreTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"piston-settings-{Guid.NewGuid():N}");

    private string SettingsPath => Path.Combine(_directory, "nested", "settings.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Get_MissingFile_ReturnsDefaults()
    {
        var store = new UserSettingsStore(SettingsPath);

        (store.Get()).ShouldBe(new UserSettings());
        (File.Exists(SettingsPath)).ShouldBeFalse();
    }

    [Fact]
    public void Update_CreatesFileAndRoundTrips()
    {
        var store = new UserSettingsStore(SettingsPath);

        var merged = store.Update(new UserSettings(new DashboardSettings(DetailPanePosition.Bottom)));

        (merged.Dashboard?.DetailPane).ShouldBe(DetailPanePosition.Bottom);
        (new UserSettingsStore(SettingsPath).Get().Dashboard?.DetailPane).ShouldBe(DetailPanePosition.Bottom);
        var json = JsonNode.Parse(File.ReadAllText(SettingsPath))!;
        (json["dashboard"]?["detailPane"]?.GetValue<string>()).ShouldBe("bottom");
    }

    [Fact]
    public void Update_PreservesUnknownKeysAndUnsetFields()
    {
        Write("""
            {
              // hand-written
              "future": { "keep": true },
              "dashboard": { "detailPane": "bottom", "theme": "dark" },
            }
            """);
        var store = new UserSettingsStore(SettingsPath);

        _ = store.Update(new UserSettings(new DashboardSettings(DetailPanePosition.Right)));
        _ = store.Update(new UserSettings());

        var json = JsonNode.Parse(File.ReadAllText(SettingsPath))!;
        (json["future"]?["keep"]?.GetValue<bool>()).ShouldBeTrue();
        (json["dashboard"]?["theme"]?.GetValue<string>()).ShouldBe("dark");
        (json["dashboard"]?["detailPane"]?.GetValue<string>()).ShouldBe("right");
    }

    [Fact]
    public void Get_InvalidJsonOrValues_ReturnsDefaults()
    {
        var store = new UserSettingsStore(SettingsPath);

        Write("{ not json");
        (store.Get()).ShouldBe(new UserSettings());

        Write("""{ "dashboard": { "detailPane": "left" } }""");
        (store.Get()).ShouldBe(new UserSettings());
    }

    [Fact]
    public void Get_UndefinedEnumValue_FallsBackToDefault()
    {
        Write("""{ "dashboard": { "detailPane": 99 } }""");
        var store = new UserSettingsStore(SettingsPath);

        var settings = store.Get();

        (settings.Dashboard?.DetailPane).ShouldBeNull();
    }

    [Fact]
    public void Update_UndefinedEnumValue_ThrowsAndDoesNotPersist()
    {
        Write("""{ "dashboard": { "detailPane": "bottom" } }""");
        var store = new UserSettingsStore(SettingsPath);

        _ = (() =>
            store.Update(new UserSettings(new DashboardSettings((DetailPanePosition)99)))).ShouldThrowExactly<ArgumentException>();

        (store.Get().Dashboard?.DetailPane).ShouldBe(DetailPanePosition.Bottom);
    }

    [Fact]
    public void Update_InvalidJson_ThrowsAndLeavesFileUntouched()
    {
        Write("{ not json");
        var store = new UserSettingsStore(SettingsPath);

        _ = (() =>
            store.Update(new UserSettings(new DashboardSettings(DetailPanePosition.Bottom)))).ShouldThrowExactly<InvalidOperationException>();
        (File.ReadAllText(SettingsPath)).ShouldBe("{ not json");
    }

    [Fact]
    public void Update_InvalidValueInFile_IsReplaced()
    {
        Write("""{ "dashboard": { "detailPane": "left" } }""");
        var store = new UserSettingsStore(SettingsPath);

        var merged = store.Update(new UserSettings(new DashboardSettings(DetailPanePosition.Bottom)));

        (merged.Dashboard?.DetailPane).ShouldBe(DetailPanePosition.Bottom);
    }

    [Fact]
    public void Update_TestTimeout_RoundTripsAndKeepsDashboardSettings()
    {
        var store = new UserSettingsStore(SettingsPath);
        _ = store.Update(new UserSettings(new DashboardSettings(DetailPanePosition.Bottom)));

        _ = store.Update(new UserSettings(Tests: new TestSettings(0)));

        var settings = new UserSettingsStore(SettingsPath).Get();
        (settings.Dashboard?.DetailPane).ShouldBe(DetailPanePosition.Bottom);
        (settings.Tests?.TimeoutSeconds).ShouldBe(0);
        (TestSettings.ResolveTimeout(settings.Tests)).ShouldBeNull();
        (TestSettings.ResolveTimeout(null)).ShouldBe(TimeSpan.FromSeconds(TestSettings.DefaultTimeoutSeconds));
        (TestSettings.ResolveTimeout(new TestSettings(90))).ShouldBe(TimeSpan.FromSeconds(90));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(TestSettings.MaxTimeoutSeconds + 1)]
    [InlineData(double.NaN)]
    public void Update_InvalidTestTimeout_ThrowsAndIsIgnoredWhenRead(double seconds)
    {
        var store = new UserSettingsStore(SettingsPath);

        _ = (() => store.Update(new UserSettings(Tests: new TestSettings(seconds)))).ShouldThrowExactly<ArgumentException>();

        Write($$"""{ "tests": { "timeoutSeconds": {{(double.IsNaN(seconds) ? "-5" : seconds.ToString(System.Globalization.CultureInfo.InvariantCulture))}} } }""");
        (store.Get().Tests?.TimeoutSeconds).ShouldBeNull();
    }

    [Fact]
    public void Constructor_RelativePath_Throws() =>
        (() => new UserSettingsStore("settings.json")).ShouldThrowExactly<ArgumentException>();

    [Fact]
    public void ResolveDefaultPath_UsesEnvironmentOverride()
    {
        var overridePath = Path.Combine(_directory, "custom.json");

        var path = UserSettingsStore.ResolveDefaultPath(
            name => name == UserSettingsStore.EnvironmentVariable ? overridePath : null,
            _ => throw new InvalidOperationException("Folder lookup should not be used."));

        (path).ShouldBe(overridePath);
    }

    [Fact]
    public void ResolveDefaultPath_RelativeOverride_Throws() =>
        (() => UserSettingsStore.ResolveDefaultPath(
            _ => "relative/settings.json",
            _ => _directory)).ShouldThrowExactly<InvalidOperationException>();

    [Fact]
    public void ResolveDefaultPath_FallsBackToApplicationData()
    {
        Environment.SpecialFolder? requested = null;

        var path = UserSettingsStore.ResolveDefaultPath(_ => null, folder =>
        {
            requested = folder;
            return _directory;
        });

        (requested).ShouldBe(Environment.SpecialFolder.ApplicationData);
        (path).ShouldBe(Path.Combine(_directory, "Piston", "settings.json"));
        (UserSettingsStore.ResolveDefaultPath(_ => null, _ => string.Empty)).ShouldBeNull();
    }

    [Fact]
    public async Task Dispatcher_GetAndUpdateSettings()
    {
        var dispatcher = new EngineCommandDispatcher(null!);
        dispatcher.SetUserSettingsStore(new UserSettingsStore(SettingsPath));

        var initial = await dispatcher.HandleCommandAsync(ProtocolMethods.SettingsGet, null, _ct);
        var updated = await dispatcher.HandleCommandAsync(
            ProtocolMethods.SettingsUpdate,
            JsonNode.Parse("""{ "dashboard": { "detailPane": "bottom" } }"""),
            _ct);

        (initial?["settings"]?.ToJsonString()).ShouldBe("{}");
        (initial?["filePath"]?.GetValue<string>()).ShouldBe(SettingsPath);
        (updated?["settings"]?["dashboard"]?["detailPane"]?.GetValue<string>()).ShouldBe("bottom");
    }

    [Fact]
    public async Task Dispatcher_InvalidSettings_IsInvalidParams()
    {
        var dispatcher = new EngineCommandDispatcher(null!);
        dispatcher.SetUserSettingsStore(new UserSettingsStore(SettingsPath));

        var ex = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.SettingsUpdate,
            JsonNode.Parse("""{ "dashboard": { "detailPane": "left" } }"""),
            _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
        (File.Exists(SettingsPath)).ShouldBeFalse();
    }

    [Fact]
    public async Task Dispatcher_UndefinedEnumValue_IsInvalidParamsAndNotPersisted()
    {
        var dispatcher = new EngineCommandDispatcher(null!);
        dispatcher.SetUserSettingsStore(new UserSettingsStore(SettingsPath));

        var ex = await (() => dispatcher.HandleCommandAsync(
            ProtocolMethods.SettingsUpdate,
            JsonNode.Parse("""{ "dashboard": { "detailPane": 99 } }"""),
            _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.InvalidParams);
        (File.Exists(SettingsPath)).ShouldBeFalse();
    }

    [Fact]
    public async Task Dispatcher_WithoutStore_IsMethodNotFound()
    {
        var dispatcher = new EngineCommandDispatcher(null!);

        var ex = await (() =>
            dispatcher.HandleCommandAsync(ProtocolMethods.SettingsGet, null, _ct)).ShouldThrowExactlyAsync<JsonRpcException>();

        (ex.Code).ShouldBe(JsonRpcErrorCodes.MethodNotFound);
    }

    private void Write(string content)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, content);
    }
}
