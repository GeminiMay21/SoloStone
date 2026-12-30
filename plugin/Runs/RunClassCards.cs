using System;
using System.Collections.Generic;
using System.Linq;

// The class-card source the run rules ship with: NativeRunModes and tests/runs both hand it to RunAdmission.Evaluate, so
// the plugin's class pools and the suite's are the same cards. Every deckable Wild collectible card of a class, one id per
// name (a reprint shares its original's name). Cards.IsFormatLegal(c, FormatType.FT_WILD) keeps playable Hero cards (the
// Death Knights) while excluding base hero portraits and hero skins (HERO* ids; skins are never collectible) and Classic
// VAN_ cards (legal in the Classic format only), so no extra filtering is needed here.
public static class RunClassCards
{
    private static readonly object cacheLock = new object();
    private static readonly Dictionary<string, SabberStoneCore.Model.Card[]> eligibleCache = new Dictionary<string, SabberStoneCore.Model.Card[]>(StringComparer.Ordinal);
    private static readonly Dictionary<string, string[]> classCardsCache = new Dictionary<string, string[]>(StringComparer.Ordinal);
    private static int cachedCardsCount = -1;
    private static object cachedPolicy;

    private static void EnsureCache()
    {
        int count = SabberStoneCore.Model.Cards.All.Count();
#if ENGINE_SOURCE
        object policy = SabberStoneCore.Model.OfflinePoolPolicy.Load();
#else
        object policy = null;
#endif
        if (cachedCardsCount == count && ReferenceEquals(cachedPolicy, policy)) return;
        eligibleCache.Clear();
        classCardsCache.Clear();
        cachedCardsCount = count;
        cachedPolicy = policy;
    }

    internal static IEnumerable<SabberStoneCore.Model.Card> Eligible(string cardClass)
    {
        string key = cardClass ?? "";
        lock (cacheLock)
        {
            EnsureCache();
            if (!eligibleCache.TryGetValue(key, out var cached))
            {
                cached = Eligible(c => c.Class.ToString() == cardClass).ToArray();
                eligibleCache[key] = cached;
            }
            return cached;
        }
    }

    private static IEnumerable<SabberStoneCore.Model.Card> Eligible(Func<SabberStoneCore.Model.Card, bool> matches) =>
        SabberStoneCore.Model.Cards.All.Where(c =>
            SabberStoneCore.Model.Cards.IsFormatLegal(c, SabberStoneCore.Enums.FormatType.FT_WILD) && matches(c))
#if ENGINE_SOURCE
            .Where(SabberStoneCore.Model.OfflinePoolPolicy.Load().AllowsCard)
            .Where(c => !SabberStoneCore.Model.GenerationBans.DraftExcluded(c))
#endif
            .OrderBy(c => c.Id, StringComparer.Ordinal);

    public static IEnumerable<string> ClassCards(string cardClass)
    {
        string key = cardClass ?? "";
        lock (cacheLock)
        {
            EnsureCache();
            if (!classCardsCache.TryGetValue(key, out var cached))
            {
                if (!eligibleCache.TryGetValue(key, out var eligible))
                {
                    eligible = Eligible(c => c.Class.ToString() == cardClass).ToArray();
                    eligibleCache[key] = eligible;
                }
                cached = eligible
                    .GroupBy(c => c.Name).Select(g => g.Select(c => c.Id).OrderBy(id => id, StringComparer.Ordinal).First())
                    .OrderBy(id => id, StringComparer.Ordinal).ToArray();
                classCardsCache[key] = cached;
            }
            return new List<string>(cached);
        }
    }

    internal static IEnumerable<SabberStoneCore.Model.Card> EligibleCards(
        Func<SabberStoneCore.Model.Card, bool> matches, Func<SabberStoneCore.Model.Card, bool> available) =>
        Eligible(matches)
            .Where(available)
#if ENGINE_SOURCE
            .Distinct(SabberStoneCore.Identity.CardIdentity.Comparer)
#else
            .GroupBy(c => c.Name).Select(g => g.First())
#endif
            .ToList();
}
