using AllMoneyBack.Migrator;

namespace AllMoneyBack.Migrator.Tests;

/// <summary>SA 15.7（TC-40）：Windows 上找不到 Asia/Taipei 時改用 Taipei Standard Time</summary>
public class TaipeiZoneTests
{
    [Test]
    public void Resolve_PrefersIana()
        => Assert.That(TaipeiZone.Resolve().BaseUtcOffset, Is.EqualTo(TimeSpan.FromHours(8)));

    [Test]
    public void Resolve_FallsBackToWindowsId()
    {
        var asked = new List<string>();
        var zone = TaipeiZone.Resolve(id =>
        {
            asked.Add(id);
            return id == "Taipei Standard Time"
                ? TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(8), id, id)
                : throw new TimeZoneNotFoundException(id);
        });
        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.EqualTo(new[] { "Asia/Taipei", "Taipei Standard Time" }));
            Assert.That(zone.Id, Is.EqualTo("Taipei Standard Time"));
        });
    }

    [Test]
    public void Resolve_NeitherFound_Throws()
        => Assert.That(() => TaipeiZone.Resolve(id => throw new TimeZoneNotFoundException(id)), Throws.TypeOf<TimeZoneNotFoundException>());
}
