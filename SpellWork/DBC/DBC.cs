using DBCD.IO;
using SpellWork.Database;
using SpellWork.DBC.Structures;
using SpellWork.Extensions;
using SpellWork.GameTables;
using SpellWork.GameTables.Structures;
using SpellWork.Properties;
using SpellWork.Spell;
using SpellWork.Utilities;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace SpellWork.DBC
{
    public static class DBC
    {
        public const string Version = "SpellWork 12.1.7";
        public const uint MaxLevel = 90;
        public const uint MaxItemLevel = 1300;

        public static Storage<AreaGroupMemberEntry>             AreaGroupMember { get; set; }
        public static Storage<AreaTableEntry>                   AreaTable { get; set; }
        public static Storage<ContentTuningEntry>               ContentTuning { get; set; }
        public static Storage<ContentTuningXExpectedEntry>      ContentTuningXExpected { get; set; }
        public static Storage<DifficultyEntry>                  Difficulty { get; set; }
        public static Storage<ExpectedStatEntry>                ExpectedStat { get; set; }
        public static Storage<ExpectedStatModEntry>             ExpectedStatMod { get; set; }
        public static Storage<MapEntry>                         Map { get; set; }
        public static Storage<MapDifficultyEntry>               MapDifficulty { get; set; }
        public static Storage<OverrideSpellDataEntry>           OverrideSpellData { get; set; }
        public static Storage<ScreenEffectEntry>                ScreenEffect { get; set; }
        public static Storage<SpellCastTimesEntry>              SpellCastTimes { get; set; }
        public static Storage<SpellCategoryEntry>               SpellCategory { get; set; }
        public static Storage<SpellDurationEntry>               SpellDuration { get; set; }
        public static Storage<SpellRadiusEntry>                 SpellRadius { get; set; }
        public static Storage<SpellRangeEntry>                  SpellRange { get; set; }
        public static Storage<SummonPropertiesEntry>            SummonProperties { get; set; }
        public static Storage<RandPropPointsEntry>              RandPropPoints { get; set; }

        public static Storage<SkillLineAbilityEntry>            SkillLineAbility { get; set; }
        public static Storage<SkillLineEntry>                   SkillLine { get; set; }

        public static readonly IDictionary<int, SpellInfo> SpellInfoStore = new ConcurrentDictionary<int, SpellInfo>();
        public static readonly IDictionary<int, ISet<int>> SpellTriggerStore = new Dictionary<int, ISet<int>>();

        public static readonly IDictionary<int, ISet<SpellInfo>> SpellModifyStoreByFamily = new Dictionary<int, ISet<SpellInfo>>();
        public static readonly IDictionary<uint, ISet<SpellInfo>> SpellModifyStoreByLabel = new Dictionary<uint, ISet<SpellInfo>>();

        private enum Progress
        {
            Hotfix = 0,
            DB2 = 5,
            Stores = 25,
            MySQLSpells = 90,
            GtScaling = 95,
            Completed = 100
        }

        public static async Task Load(Action<int> progressCallback)
        {
            var progressHandler = new ProgressHandler(progressCallback);

            HotfixReader hotfixReader = null;
            try
            {
                hotfixReader = new HotfixReader(Settings.Default.HotfixCachePath);
            }
            catch (Exception)
            {
                Console.WriteLine(
                    $"Hotfix cache {Settings.Default.HotfixCachePath} cannot be loaded, ignoring!");
            }

            progressHandler.SetProgress((int)Progress.DB2);

            var dbcProperties = typeof(DBC).GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var dbcPropertiesFiltered = dbcProperties.Where(dbc => dbc.PropertyType.IsGenericType && dbc.PropertyType.GetGenericTypeDefinition() == typeof(Storage<>));
            progressHandler.StartStepsProgress(dbcPropertiesFiltered.Count(), (int)Progress.Stores);

            Parallel.ForEach(dbcProperties, dbc =>
               {
                   var name = dbc.Name;

                   try
                   {
                       dbc.SetValue(null, CreateInstance(dbc.PropertyType, name, hotfixReader));
                   }
                   catch (DirectoryNotFoundException)
                   {
                   }
                   catch (TargetInvocationException tie)
                   {
                       if (tie.InnerException is ArgumentException)
                           throw new ArgumentException($"Failed to load {name}.db2: {tie.InnerException.Message}");
                       throw;
                   }
                   finally
                   {
                       progressHandler.IncrementStepsProgress();
                   }
               });

            progressHandler.SetProgress((int)Progress.Stores);

            {
                var spells = LoadStorage("Spell", CreateInstance<SpellEntry>, hotfixReader);
                var spellNames = LoadStorage("SpellName", CreateInstance<SpellNameEntry>, hotfixReader);
                foreach (var spell in spellNames)
                    SpellInfoStore[(int) spell.Value.ID] = new SpellInfo(spell.Value.Name, spells.GetValue((int) spell.Value.ID));
            }

            List<Action> storeProcessingActions = new List<Action>
            {
                () =>
                {
                    var spellMiscs = LoadStorage("SpellMisc", CreateInstance<SpellMiscEntry>, hotfixReader);
                    foreach (var spellMisc in spellMiscs.Values)
                    {
                        if (spellMisc.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(spellMisc.SpellID, out var spell))
                            continue;

                        spell.Misc = spellMisc;

                        if (SpellDuration.TryGetValue(spellMisc.DurationIndex, out var durationEntry))
                            spell.DurationEntry = durationEntry;

                        if (SpellDuration.TryGetValue(spellMisc.PvPDurationIndex, out var pvpDurationEntry))
                            spell.PvpDurationEntry = pvpDurationEntry;

                        if (SpellRange.TryGetValue(spellMisc.RangeIndex, out var rangeEntry))
                            spell.Range = rangeEntry;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellEffects = LoadStorage("SpellEffect", CreateInstance<SpellEffectEntry>, hotfixReader);
                    foreach (var effect in spellEffects.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(effect.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"Spell effect {effect.ID} is referencing unknown spell {effect.SpellID}, ignoring!");
                            continue;
                        }

                        spellInfo.SpellEffectInfoStore.Add(new SpellEffectInfo(effect)); // Helper

                        var triggerId = effect.EffectTriggerSpell;
                        if (triggerId != 0)
                        {
                            if (SpellTriggerStore.TryGetValue(triggerId, out var trigger))
                                trigger.Add(effect.SpellID);
                            else
                                SpellTriggerStore.Add(triggerId, new SortedSet<int> { effect.SpellID });
                        }

                        var spellLabelAffectingOtherSpells = SpellInfo.GetSpellLabelAffectingOtherSpells(effect);
                        if (spellLabelAffectingOtherSpells.HasValue)
                        {
                            if (SpellModifyStoreByLabel.TryGetValue(spellLabelAffectingOtherSpells.Value, out var spells))
                                spells.Add(spellInfo);
                            else
                                SpellModifyStoreByLabel.Add(spellLabelAffectingOtherSpells.Value, new SortedSet<SpellInfo>(SpellInfo.Comparer.Instance){ spellInfo });
                        }
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellTargetRestrictions = LoadStorage("SpellTargetRestrictions", CreateInstance<SpellTargetRestrictionsEntry>, hotfixReader);
                    foreach (var spellTargetRestriction in spellTargetRestrictions.Values)
                    {
                        if (spellTargetRestriction.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(spellTargetRestriction.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellTargetRestrictions: Unknown spell {spellTargetRestriction.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.TargetRestrictions = spellTargetRestriction;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellXSpellVisuals = LoadStorage("SpellXSpellVisual", CreateInstance<SpellXSpellVisualEntry>, hotfixReader);
                    foreach (var spellXSpellVisual in spellXSpellVisuals.Values.Where(effect => effect.CasterPlayerConditionID == 0))
                    {
                        if (spellXSpellVisual.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(spellXSpellVisual.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellXSpellVisual: Unknown spell {spellXSpellVisual.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.SpellXSpellVisual = spellXSpellVisual;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellScalings = LoadStorage("SpellScaling", CreateInstance<SpellScalingEntry>, hotfixReader);
                    foreach (var spellScaling in spellScalings.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(spellScaling.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellScaling: Unknown spell {spellScaling.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Scaling = spellScaling;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellAuraOptions = LoadStorage("SpellAuraOptions", CreateInstance<SpellAuraOptionsEntry>, hotfixReader);
                    var spellProcsPerMinutes = LoadStorage("SpellProcsPerMinute", CreateInstance<SpellProcsPerMinuteEntry>, hotfixReader);
                    foreach (var auraOptions in spellAuraOptions.Values)
                    {
                        if (auraOptions.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(auraOptions.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellAuraOptions: Unknown spell {auraOptions.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.AuraOptions = auraOptions;
                        if (auraOptions.SpellProcsPerMinuteID != 0)
                            SpellInfoStore[auraOptions.SpellID].ProcsPerMinute = spellProcsPerMinutes[auraOptions.SpellProcsPerMinuteID];
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellAuraRestrictions = LoadStorage("SpellAuraRestrictions", CreateInstance<SpellAuraRestrictionsEntry>, hotfixReader);
                    foreach (var auraRestrictions in spellAuraRestrictions.Values)
                    {
                        if (auraRestrictions.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(auraRestrictions.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellAuraRestrictions: Unknown spell {auraRestrictions.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.AuraRestrictions = auraRestrictions;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellCategories = LoadStorage("SpellCategories", CreateInstance<SpellCategoriesEntry>, hotfixReader);
                    foreach (var categories in spellCategories.Values)
                    {
                        if (categories.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(categories.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellCategories: Unknown spell {categories.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Categories = categories;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellCastingRequirements = LoadStorage("SpellCastingRequirements", CreateInstance<SpellCastingRequirementsEntry>, hotfixReader);
                    foreach (var castingRequirements in spellCastingRequirements.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(castingRequirements.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellCastingRequirements: Unknown spell {castingRequirements.SpellID} referenced, ignoring!");
                            return;
                        }

                        spellInfo.CastingRequirements = castingRequirements;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellClassOptions = LoadStorage("SpellClassOptions", CreateInstance<SpellClassOptionsEntry>, hotfixReader);
                    foreach (var classOptions in spellClassOptions.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(classOptions.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellClassOptions: Unknown spell {classOptions.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.ClassOptions = classOptions;

                        if (SpellModifyStoreByFamily.TryGetValue(classOptions.SpellClassSet, out var spells))
                            spells.Add(spellInfo);
                        else
                            SpellModifyStoreByFamily.Add(classOptions.SpellClassSet, new SortedSet<SpellInfo>(SpellInfo.Comparer.Instance){ spellInfo });
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellCooldowns = LoadStorage("SpellCooldowns", CreateInstance<SpellCooldownsEntry>, hotfixReader);
                    foreach (var cooldowns in spellCooldowns.Values)
                    {
                        if (cooldowns.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(cooldowns.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellCooldowns: Unknown spell {cooldowns.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Cooldowns = cooldowns;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellInterrupts = LoadStorage("SpellInterrupts", CreateInstance<SpellInterruptsEntry>, hotfixReader);
                    foreach (var interrupt in spellInterrupts)
                    {
                        if (interrupt.Value.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(interrupt.Value.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellInterrupts: Unknown spell {interrupt.Value.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Interrupts = interrupt.Value;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellEquippedItems = LoadStorage("SpellEquippedItems", CreateInstance<SpellEquippedItemsEntry>, hotfixReader);
                    foreach (var equippedItems in spellEquippedItems.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(equippedItems.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellEquippedItems: Unknown spell {equippedItems.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.EquippedItems = equippedItems;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellLabels = LoadStorage("SpellLabel", CreateInstance<SpellLabelEntry>, hotfixReader);
                    foreach (var label in spellLabels.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(label.SpellID, out var spellInfo))
                        {
                            Console.WriteLine($"SpellLabel: Unknown spell {label.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Labels.Add(label.LabelID);
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellLevels = LoadStorage("SpellLevels", CreateInstance<SpellLevelsEntry>, hotfixReader);
                    foreach (var levels in spellLevels.Values)
                    {
                        if (levels.DifficultyID != 0)
                            continue;

                        if (!SpellInfoStore.TryGetValue(levels.SpellID, out var spellInfo))
                        {
                            Console.WriteLine($"SpellLevels: Unknown spell {levels.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Levels = levels;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellPowers = LoadStorage("SpellPower", CreateInstance<SpellPowerEntry>, hotfixReader);
                    foreach (var power in spellPowers.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(power.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellPower: Unknown spell {power.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Powers.Add(power);
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellReagents = LoadStorage("SpellReagents", CreateInstance<SpellReagentsEntry>, hotfixReader);
                    foreach (var reagents in spellReagents.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(reagents.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellReagents: Unknown spell {reagents.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Reagents = reagents;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellReagentsCurrencies = LoadStorage("SpellReagentsCurrency", CreateInstance<SpellReagentsCurrencyEntry>, hotfixReader);
                    foreach (var spellReagentsCurrency in spellReagentsCurrencies.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(spellReagentsCurrency.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellReagentsCurrency: Unknown spell {spellReagentsCurrency.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.ReagentsCurrency.Add(spellReagentsCurrency);
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellShapeshifts = LoadStorage("SpellShapeshift", CreateInstance<SpellShapeshiftEntry>, hotfixReader);
                    foreach (var spellShapeshift in spellShapeshifts.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(spellShapeshift.SpellID, out var spellInfo))
                        {
                            Console.WriteLine(
                                $"SpellShapeshift: Unknown spell {spellShapeshift.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Shapeshift = spellShapeshift;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellTotems = LoadStorage("SpellTotems", CreateInstance<SpellTotemsEntry>, hotfixReader);
                    foreach (var spellTotem in spellTotems.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(spellTotem.SpellID, out var spellInfo))
                        {
                            Console.WriteLine($"SpellTotems: Unknown spell {spellTotem.SpellID} referenced, ignoring!");
                            continue;
                        }

                        spellInfo.Totems = spellTotem;
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var spellXDescriptionVariables = LoadStorage("SpellXDescriptionVariables", CreateInstance<SpellXDescriptionVariablesEntry>, hotfixReader);
                    var spellDescriptionVariables = LoadStorage("SpellDescriptionVariables", CreateInstance<SpellDescriptionVariablesEntry>, hotfixReader);
                    foreach (var descriptionVariable in spellXDescriptionVariables.Values)
                    {
                        if (!SpellInfoStore.TryGetValue(descriptionVariable.SpellID, out var spellInfo))
                        {
                            Console.WriteLine($"SpellXDescriptionVariables: Unknown spell {descriptionVariable.SpellID} referenced, ignoring!");
                            continue;
                        }
                        spellInfo.DescriptionVariables = spellDescriptionVariables.GetValue(descriptionVariable.SpellDescriptionVariablesID);
                    }
                    progressHandler.IncrementStepsProgress();
                },
                () =>
                {
                    var itemEffects = LoadStorage("ItemEffect", CreateInstance<ItemEffectEntry>, hotfixReader);
                    var itemSparses = LoadStorage("ItemSparse", CreateInstance<ItemSparseEntry>, hotfixReader);
                    var itemXItemEffects = LoadStorage("ItemXItemEffect", CreateInstance<ItemXItemEffectEntry>, hotfixReader);

                    foreach (var itemXItemEffect in itemXItemEffects.Values)
                    {
                        if (!itemEffects.TryGetValue(itemXItemEffect.ItemEffectID, out var itemEffect))
                            continue;

                        if (!SpellInfoStore.ContainsKey(itemEffect.SpellID))
                            continue;

                        itemEffect.ItemID = itemXItemEffect.ItemID;
                        if (itemSparses.TryGetValue(itemXItemEffect.ItemID, out var item))
                            itemEffect.Item = item;

                        SpellInfoStore[itemEffect.SpellID].ItemEffects.Add(itemEffect);
                    }
                    progressHandler.IncrementStepsProgress();
                }
            };

            progressHandler.StartStepsProgress(storeProcessingActions.Count, (int)Progress.MySQLSpells);

            await Task.WhenAll(storeProcessingActions.Select(Task.Run));

            progressHandler.SetProgress((int)Progress.MySQLSpells);

            MySqlConnection.LoadServersideSpells();

            progressHandler.SetProgress((int)Progress.GtScaling);

            GameTable<GtSpellScalingEntry>.Open($@"{Settings.Default.GtPath}\SpellScaling.txt");

            progressHandler.SetProgress((int)Progress.Completed);
        }

        private static dynamic CreateInstance(Type type, string name, HotfixReader hotfixReader)
        {
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Storage<>))
                return default;

            var db2Reader = new DBParser($@"{Settings.Default.DbcPath}\{Settings.Default.Locale}\{name}.db2");

            dynamic storage = Activator.CreateInstance(type, db2Reader);

            if (hotfixReader != null)
                hotfixReader.ApplyHotfixes(storage, db2Reader);

            return storage;
        }

        private static Storage<TRow> CreateInstance<TRow>(DBParser db2Reader) where TRow : class, new()
        {
            return new Storage<TRow>(db2Reader);
        }

        private static Storage<TRow> LoadStorage<TRow>(string name, Func<DBParser, Storage<TRow>> storageFactory, HotfixReader hotfixReader) where TRow : class, new()
        {
            var db2Reader = new DBParser($@"{Settings.Default.DbcPath}\{Settings.Default.Locale}\{name}.db2");

            var storage = storageFactory(db2Reader);;

            hotfixReader?.ApplyHotfixes(storage, db2Reader);

            return storage;
        }

        public static uint SelectedLevel = MaxLevel;
        public static uint SelectedItemLevel = 298;
        public static MapDifficultyEntry SelectedMapDifficulty;
    }
}
