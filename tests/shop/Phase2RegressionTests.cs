using System;
using System.IO;
using System.Linq;
using System.Xml.Serialization;

internal static class Phase2RegressionTests
{
    private static string ToXml<T>(T value)
    {
        var xml = new XmlSerializer(typeof(T));
        using var writer = new StringWriter();
        xml.Serialize(writer, value);
        return writer.ToString();
    }

    internal static void Run(string root, Action<bool, string> check)
    {
        var shop = LocalShop.Default;

        // 1. CopyProduct / CopyRecipe full-field fidelity and detachment.
        foreach (var product in shop.Products)
        {
            var copy = LocalShop.CopyProduct(product);
            check(!ReferenceEquals(product, copy), "CopyProduct returns distinct instance");
            check(ToXml(product) == ToXml(copy), "CopyProduct preserves every field for " + product.Id);
        }
        check(LocalShop.CopyProduct(null) == null, "CopyProduct handles null");
        var firstProduct = shop.Products[0];
        string originalId = firstProduct.Id;
        firstProduct.Id = "mutated";
        check(shop.Product(originalId).Id == originalId, "mutating returned product copy does not affect catalog");

        foreach (var recipe in shop.Recipes)
        {
            var copy = LocalShop.CopyRecipe(recipe);
            check(!ReferenceEquals(recipe, copy), "CopyRecipe returns distinct instance");
            check(ToXml(recipe) == ToXml(copy), "CopyRecipe preserves every field for " + recipe.Id);
        }
        check(LocalShop.CopyRecipe(null) == null, "CopyRecipe handles null");
        var firstRecipe = shop.Recipes[0];
        int originalCards = firstRecipe.Cards.Count;
        firstRecipe.Cards.Clear();
        check(shop.Recipe(firstRecipe.Id).Cards.Count == originalCards, "mutating returned recipe copy does not affect catalog");

        // 2. TotalOwnedSnapshot caching, invalidation, and agreement with NativeUIProjection.TotalOwned.
        string profileDir = Path.Combine(root, "phase2-catalog");
        Directory.CreateDirectory(profileDir);
        string profilePath = Path.Combine(profileDir, "profile.xml");
        using (var profile = new LocalProfile(profilePath))
        {
            var snap1 = profile.TotalOwnedSnapshot();
            var snap2 = profile.TotalOwnedSnapshot();
            check(ReferenceEquals(snap1, snap2), "TotalOwnedSnapshot is cached while ledger is unchanged");
            var projected = NativeUIProjection.TotalOwned(profile);
            check(snap1.Count == projected.Count && snap1.All(kv => projected.TryGetValue(kv.Key, out int v) && v == kv.Value),
                "TotalOwnedSnapshot matches NativeUIProjection.TotalOwned");

            profile.SelectCardBack(0);
            var snap3 = profile.TotalOwnedSnapshot();
            check(!ReferenceEquals(snap1, snap3), "TotalOwnedSnapshot invalidates on commit");

            // 3. PendingRewardPresentationId / HasPendingRewardPresentation fast path (null, last match, non-last match).
            check(profile.PendingRewardPresentationId == null && !profile.HasPendingRewardPresentation,
                "no pending reward presentation initially");
            var m1 = profile.Begin("mage", "priest", 101);
            profile.Settle(m1.Id, "Won", 8, false);
            check(profile.PendingRewardPresentationId == m1.Id && profile.HasPendingRewardPresentation
                && profile.PendingRewardPresentation?.Id == m1.Id,
                "pending reward presentation resolves last match");
            profile.AcknowledgeRewardPresentation(m1.Id);
            check(profile.PendingRewardPresentationId == null && !profile.HasPendingRewardPresentation,
                "pending reward presentation clears after ack");

            // Non-last match fallback: append a second settled match and point PendingRewardPresentationId at m1.
            var m2 = profile.Begin("mage", "priest", 102);
            profile.Settle(m2.Id, "Lost", 8, false);
            profile.AcknowledgeRewardPresentation(m2.Id);
            var dataField = typeof(LocalProfile).GetField("data", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var raw = (LocalProfileData)dataField.GetValue(profile)!;
            raw.PendingRewardPresentationId = m1.Id;
            check(profile.PendingRewardPresentationId == m1.Id && profile.HasPendingRewardPresentation
                && profile.PendingRewardPresentation?.Id == m1.Id,
                "pending reward presentation resolves non-last match via fallback scan");
            raw.PendingRewardPresentationId = null;
        }

        // 4. ProfileCatalog.ReadSnapshot matches List + SelectedId.
        string catalogPath = Path.DirectorySeparatorChar == '/' && profilePath.StartsWith("/var/", StringComparison.Ordinal)
            ? "/private" + profilePath : profilePath;
        var snapshot = ProfileCatalog.ReadSnapshot(catalogPath);
        var list = ProfileCatalog.List(catalogPath);
        string selected = ProfileCatalog.SelectedId(catalogPath);
        check(snapshot.SelectedId == selected, "ReadSnapshot.SelectedId matches SelectedId");
        check(snapshot.Slots.Count == list.Count
            && snapshot.Slots.Select(s => s.Id + "|" + s.Name + "|" + s.Unavailable)
                .SequenceEqual(list.Select(s => s.Id + "|" + s.Name + "|" + s.Unavailable)),
            "ReadSnapshot.Slots matches List");

        // 5. CollectionAchievementTracker preserves first-completed-expansion provenance across draws.
        var rostersMethod = typeof(LocalProfile).GetMethod("ExpansionRosters", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var rosters = (System.Collections.Generic.IReadOnlyDictionary<string, SabberStoneCore.Model.Card[]>)rostersMethod.Invoke(null, null)!;
        var orderedKeys = rosters.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        if (orderedKeys.Length >= 2)
        {
            string earlierKey = orderedKeys[0];
            string laterKey = orderedKeys[orderedKeys.Length - 1];
            var earlierCard = rosters[earlierKey][0];
            var laterCard = rosters[laterKey][0];
            var synthetic = new LocalProfileData {
                Version = LocalProfile.SaveVersion,
                Achievements = new LocalAchievementState(),
                Collection = new System.Collections.Generic.List<LocalCardCount>(),
                PremiumCollection = new System.Collections.Generic.List<LocalCardCount>(),
                UnopenedPacks = new System.Collections.Generic.List<LocalPackCount>()
            };
            var playsetMethod = typeof(LocalProfile).GetMethod("Playset", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var countsById = new System.Collections.Generic.Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string key in new[] { earlierKey, laterKey })
                foreach (var card in rosters[key])
                    countsById[LocalCardCatalog.CopyGroup(card.Id)] = (int)playsetMethod.Invoke(null, new object[] { card.Id })!;
            string earlierGroup = LocalCardCatalog.CopyGroup(earlierCard.Id);
            string laterGroup = LocalCardCatalog.CopyGroup(laterCard.Id);
            countsById[earlierGroup] = Math.Max(0, countsById[earlierGroup] - 1);
            countsById[laterGroup] = Math.Max(0, countsById[laterGroup] - 1);
            foreach (var kv in countsById)
                if (kv.Value > 0)
                    synthetic.Collection.Add(new LocalCardCount { Id = kv.Key, Count = kv.Value, Acquired = kv.Value });

            var tracker = new LocalProfile.CollectionAchievementTracker(synthetic);
            check(!tracker.Done, "tracker starts active when two expansions are each one card short");

            // Draw 1 completes the alphabetically LATER expansion first.
            var laterRow = synthetic.Collection.SingleOrDefault(r => r.Id == laterGroup);
            if (laterRow == null) { laterRow = new LocalCardCount { Id = laterGroup }; synthetic.Collection.Add(laterRow); }
            laterRow.Count++; laterRow.Acquired++;
            tracker.OnPackDrawn(synthetic, new[] { new LocalPackCard { Id = laterCard.Id, Premium = 0 } });
            check(tracker.Done && synthetic.Achievements.Career.CompletedExpansion == laterKey,
                "tracker credits the first-completed expansion (" + laterKey + ") instead of " + earlierKey);

            // Draw 2 completes the alphabetically EARLIER expansion second; provenance must not change.
            var earlierRow = synthetic.Collection.SingleOrDefault(r => r.Id == earlierGroup);
            if (earlierRow == null) { earlierRow = new LocalCardCount { Id = earlierGroup }; synthetic.Collection.Add(earlierRow); }
            earlierRow.Count++; earlierRow.Acquired++;
            tracker.OnPackDrawn(synthetic, new[] { new LocalPackCard { Id = earlierCard.Id, Premium = 0 } });
            check(synthetic.Achievements.Career.CompletedExpansion == laterKey,
                "later draw never overwrites first-completed expansion provenance");
        }
    }
}
