using System.Text;
using System.Text.Json;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace UnitTests.Machine;

/// <summary>
/// RRF reports heat.mainsFrequency and heat.mainsOffset as live fields while it can measure them (Heat.cpp, Heat::objectModelTable)
/// and leaves them out of the live response like every other null value while it can not. Plugins that record a print must see both
/// </summary>
[TestFixture("mainsFrequency", "49.98", "50.01")]
[TestFixture("mainsOffset", "0.41", "-0.07")]
public class MainsFrequency(string key, string first, string second)
{
    private static void Update(ObjectModel model, string heat, ModelUpdateScope scope)
    {
        Utf8JsonReader reader = new(Encoding.UTF8.GetBytes(heat));
        Assert.That(reader.Read(), Is.True);
        Assert.That(model.UpdateFromFirmwareJsonReader("heat", ref reader, 0, true, scope), Is.True);
    }

    private string Value(ObjectModel model)
    {
        using JsonDocument json = JsonDocument.Parse(model.ToString());
        return json.RootElement.GetProperty("heat").GetProperty(key).GetRawText();
    }

    [Test]
    public void IsNullByDefault() => Assert.That(Value(new ObjectModel()), Is.EqualTo("null"));

    [Test]
    public void FollowsLiveResponses()
    {
        ObjectModel model = new();
        Update(model, $"{{\"heaters\":[],\"{key}\":{first}}}", ModelUpdateScope.Live);
        Assert.That(Value(model), Is.EqualTo(first));

        Update(model, $"{{\"heaters\":[],\"{key}\":{second}}}", ModelUpdateScope.Live);
        Assert.That(Value(model), Is.EqualTo(second));

        Update(model, "{\"heaters\":[]}", ModelUpdateScope.Live);
        Assert.That(Value(model), Is.EqualTo("null"), "the last value stays after RRF lost the mains");
    }

    [Test]
    public void DoesNotChangeTheOtherValue()
    {
        ObjectModel model = new();
        Update(model, "{\"heaters\":[],\"mainsFrequency\":49.98,\"mainsOffset\":0.41}", ModelUpdateScope.Live);
        Assert.That(model.Heat.MainsFrequency, Is.EqualTo(49.98F));
        Assert.That(model.Heat.MainsOffset, Is.EqualTo(0.41F));
    }
}
