using System.Text;
using System.Text.Json;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace UnitTests.Machine;

/// <summary>
/// RRF reports heat.mainsFrequency as a live field while it follows the mains (Heat.cpp, Heat::objectModelTable) and leaves it out
/// of the live response like every other null value while it does not. Plugins that record a print must see both
/// </summary>
[TestFixture]
public class MainsFrequency
{
    private static void Update(ObjectModel model, string heat, ModelUpdateScope scope)
    {
        Utf8JsonReader reader = new(Encoding.UTF8.GetBytes(heat));
        Assert.That(reader.Read(), Is.True);
        Assert.That(model.UpdateFromFirmwareJsonReader("heat", ref reader, 0, true, scope), Is.True);
    }

    [Test]
    public void IsNullByDefault()
    {
        using JsonDocument json = JsonDocument.Parse(new ObjectModel().ToString());
        Assert.That(json.RootElement.GetProperty("heat").GetProperty("mainsFrequency").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public void FollowsLiveResponses()
    {
        ObjectModel model = new();
        Update(model, "{\"heaters\":[],\"mainsFrequency\":49.98}", ModelUpdateScope.Live);
        Assert.That(model.Heat.MainsFrequency, Is.EqualTo(49.98F));
        using (JsonDocument json = JsonDocument.Parse(model.ToString()))
        {
            Assert.That(json.RootElement.GetProperty("heat").GetProperty("mainsFrequency").GetRawText(), Is.EqualTo("49.98"));
        }

        Update(model, "{\"heaters\":[],\"mainsFrequency\":50.01}", ModelUpdateScope.Live);
        Assert.That(model.Heat.MainsFrequency, Is.EqualTo(50.01F));

        Update(model, "{\"heaters\":[]}", ModelUpdateScope.Live);
        Assert.That(model.Heat.MainsFrequency, Is.Null, "the last frequency stays after RRF lost the mains");
    }
}
