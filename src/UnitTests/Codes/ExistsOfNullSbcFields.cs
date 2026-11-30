using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer;
using DuetControlServer.Codes.Meta;
using DuetControlServer.Codes.Meta.Parsing;
using DuetControlServer.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using DcsModel = DuetControlServer.Model.ObjectModel;

namespace UnitTests.Codes;

/// <summary>
/// exists() of object model fields that DSF owns in SBC mode and whose value is null (finding EV1 of design/open-findings.md).
/// RRF yields false for an object model value that is null (ObjectModel.cpp:1347-1351 at RRF 00da63feb), as documented: "a valid object model
/// element name and the element is not null" (wiki Gcode_meta_commands.md:465). Variables exist even if they are null (GetVariableValue,
/// ExpressionParser.cpp:2482 and :2527), and RRF looks up job.file.customInfo as variables (:2408-2413)
/// </summary>
[TestFixture]
public class ExistsOfNullSbcFields
{
    private FakeFirmwareHost _host = null!;

    [SetUp]
    public async Task SetUp()
    {
        _host = await FakeFirmwareHost.StartAsync();
        using (await _host.Model.AccessReadWriteAsync())
        {
            _host.Model.Network.CorsSite = null;
            _host.Model.State.StartupError = null;
            _host.Model.Network.Interfaces.Clear();
            _host.Model.Network.Interfaces.Add(new NetworkInterface { Type = NetworkInterfaceType.Ethernet });
        }
    }

    [TearDown]
    public async Task TearDown() => await _host.DisposeAsync();

    private Functions Functions => _host.Services.GetServices<IHostedService>().OfType<Functions>().Single();

    [Test]
    public async Task NullFieldEvaluatedByDsf()
    {
        // These expressions hold only SBC fields, so DSF evaluates them itself (Expressions.ExpressionContext.TryResolveIdentifier)
        Assert.That(await _host.ExecuteAsync("echo exists(network.corsSite), exists(state.startupError), exists(network.interfaces[0].ssid)"), Is.EqualTo("false false false\n"));

        // A path below a null object did not exist before either (Filter.cs:599-602), like in RRF (ObjectModel.cpp:1612-1619)
        Assert.That(await _host.ExecuteAsync("echo exists(state.startupError.file)"), Is.EqualTo("false\n"));

        using (await _host.Model.AccessReadWriteAsync())
        {
            _host.Model.Network.CorsSite = "*";
            _host.Model.State.StartupError = new StartupError { File = "0:/sys/config.g", Line = 1, Message = "error" };
        }
        Assert.That(await _host.ExecuteAsync("echo exists(network.corsSite), exists(state.startupError), exists(state.startupError.file)"), Is.EqualTo("true true true\n"));
    }

    [Test]
    public async Task NullFieldInExpressionForFirmware()
    {
        // With a firmware field in the expression, DSF puts the result of its own exists() in and RRF evaluates the rest (Functions.Exists)
        Assert.That(await _host.ExecuteAsync("echo exists(network.corsSite) ^ move.axes[0].letter"), Is.EqualTo("falseX\n"));
        Assert.That(await Functions.Exists(CodeChannel.HTTP, "exists", [" network.interfaces[0].ssid "]), Is.EqualTo(false));

        using (await _host.Model.AccessReadWriteAsync())
        {
            _host.Model.Network.CorsSite = "*";
        }
        Assert.That(await _host.ExecuteAsync("echo exists(network.corsSite) ^ move.axes[0].letter"), Is.EqualTo("trueX\n"));
    }

    [Test]
    public async Task SameAsFirmwareForItsOwnNullField()
    {
        // The fake firmware answers exists() of its own fields like ObjectModel.cpp:1347-1351, so a null field of RRF and one of DSF agree
        _host.Firmware.ObjectModel.Set("state.messageBox", null);
        Assert.That(await _host.ExecuteAsync("echo exists(state.messageBox), exists(network.corsSite)"), Is.EqualTo("false false\n"));
    }

    [Test]
    public async Task NullArrayElement()
    {
        // An array element that is null does not exist either (GetObjectValue passes the element on to ObjectModel.cpp:1347-1351)
        using (await _host.Model.AccessReadWriteAsync())
        {
            _host.Model.Plugins["P"] = new Plugin { Id = "P" };
            _host.Model.Plugins["P"]!.Data["a"] = JsonSerializer.SerializeToElement(new int?[] { 1, null });
        }
        Assert.That(await _host.ExecuteAsync("echo exists(plugins.P.data.a[0]), exists(plugins.P.data.a[1]), exists(plugins.P.data.a[2])"), Is.EqualTo("true false false\n"));
        Assert.That(await Functions.Exists(CodeChannel.HTTP, "exists", ["plugins.P.data.a[1]"]), Is.EqualTo(false));
    }

    [Test]
    public async Task NullCustomInfoValueIsVariable()
    {
        // RRF looks up job.file.customInfo as variables (ExpressionParser.cpp:2408-2413), and a variable or a variable's array element that is
        // null exists (:2527, :2482). So these stay true
        using (await _host.Model.AccessReadWriteAsync())
        {
            _host.Model.Job.File.CustomInfo["n"] = JsonSerializer.SerializeToElement<object?>(null);
            _host.Model.Job.File.CustomInfo["a"] = JsonSerializer.SerializeToElement(new int?[] { 1, null });
        }
        Assert.That(await _host.ExecuteAsync("echo exists(job.file.customInfo.n), exists(job.file.customInfo.a[1]), exists(job.file.customInfo.a[2])"), Is.EqualTo("true true false\n"));
        Assert.That(await Functions.Exists(CodeChannel.HTTP, "exists", ["job.file.customInfo.a[1]"]), Is.EqualTo(true));
    }

    [Test]
    public void NullGlobalInWholeMirrorMode()
    {
        // A global variable that is null exists (ExpressionParser.cpp:2388-2393, :2527). DSF answers exists() of a global only when it
        // evaluates the whole mirror, which no caller does yet (Expressions.cs, the ExpressionContext calls with evaluateAllObjectModelFields false)
        DcsModel model = new(new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<DcsModel>.Instance, Options.Create(new Settings()));
        Filter filter = new(model);
        Expressions.ExpressionContext context = new(new Expressions(filter, model, null!), () => null, 0, filter, true);
        model.Global["g"] = null;
        model.Global["h"] = JsonSerializer.SerializeToElement(1);
        using (model.AccessReadOnly())
        {
            Assert.That(MetaExpressionParser.TryEvaluate("exists(global.g) && exists(global.h) && !exists(global.i)", context, out object? value), Is.True);
            Assert.That(value, Is.EqualTo(true));
        }
    }
}
