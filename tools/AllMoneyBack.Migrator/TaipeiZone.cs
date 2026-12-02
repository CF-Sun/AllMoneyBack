namespace AllMoneyBack.Migrator;

/// <summary>
/// [新增] 台北時區（SA 15.7，TC-40）：先找 IANA 的 Asia/Taipei，找不到（舊版 Windows 未啟用 ICU）改用 Windows 的 Taipei Standard Time。
/// </summary>
public static class TaipeiZone
{
    public static readonly string[] Ids = ["Asia/Taipei", "Taipei Standard Time"];

    public static TimeZoneInfo Resolve(Func<string, TimeZoneInfo>? find = null)
    {
        find ??= TimeZoneInfo.FindSystemTimeZoneById;
        foreach (var id in Ids)
        {
            try
            {
                return find(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        throw new TimeZoneNotFoundException("找不到台北時區（Asia/Taipei 或 Taipei Standard Time）");
    }
}
