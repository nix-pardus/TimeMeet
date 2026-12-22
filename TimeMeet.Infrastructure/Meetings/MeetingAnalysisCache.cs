using Microsoft.Extensions.Caching.Memory;

namespace TimeMeet.Infrastructure.Meetings;

internal static class MeetingAnalysisCache
{
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(2);

    public static string IntervalKey(string shortCode) => $"meeting-analysis:intervals:{shortCode}";
    public static string HeatmapKey(string shortCode) => $"meeting-analysis:heatmap:{shortCode}";
    public static MemoryCacheEntryOptions EntryOptions() => new MemoryCacheEntryOptions().SetAbsoluteExpiration(Duration);

    public static void Invalidate(IMemoryCache? cache, string shortCode)
    {
        cache?.Remove(IntervalKey(shortCode));
        cache?.Remove(HeatmapKey(shortCode));
    }
}
