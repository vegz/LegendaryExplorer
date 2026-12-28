using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Kismet;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.UnrealScript;
using LegendaryExplorerCore.UnrealScript.Compiling.Errors;

namespace LegendaryExplorer.Tools.PathfindingEditor
{
    /// <summary>
    /// Adds enemies to LE1 levels, either by placing them directly or by adding a Kismet spawner. No UI code in here.
    /// </summary>
    public static class EnemyPlacer
    {
        /// <summary>An enemy that can be copied out of a level, from the game or a mod.</summary>
        public sealed record Enemy(string Name, string File, string Pawn)
        {
            /// <summary>The DLC mod folder that File is in. Null for the game's own files.</summary>
            public string Mod { get; init; }

            /// <summary>For enemies that only exist as an actor type. Pawn is then a vanilla enemy with the same body, and gets this type and its armor.</summary>
            public ModActorType CustomType { get; init; }

            public override string ToString() => Name;
        }

        /// <param name="ArmorMaterial">Number of the armor material the type uses, which is its m_nMaterialConfig + 1</param>
        public sealed record ModActorType(string Mod, string File, string ActorType, int ArmorMaterial);

        public enum SpawnTrigger
        {
            /// <summary>Spawns when the player gets close to the spot</summary>
            PlayerNearby,
            /// <summary>Spawns when the level finishes loading</summary>
            LevelLoaded,
            /// <summary>Spawns when a remote event is activated</summary>
            RemoteEvent
        }

        public sealed record Result(List<ExportEntry> Added, List<string> Problems);

        private const string SquadTag = "LEX_Enemies";
        private const string FactoryClassName = "LEXSeqAct_EnemyFactory";
        private const string SquadFile = "BIOA_ICE50_04_DSG.pcc";
        private const string TriggerFile = "BIOA_ICE50_08_DSG.pcc";
        private const string TriggerName = "BioTrigger_1";

        // The game also has a file for each voice, but those don't have the audio in them
        private static readonly Dictionary<string, string> VoiceFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            ["human_male_1_ss"] = "BIOA_ICE20_06_DSG_LOC_INT.pcc",
            ["human_male_2_ss"] = "BIOA_ICE20_06_DSG_LOC_INT.pcc",
            ["human_female_1_ss"] = "BIOA_ICE20_06_DSG_LOC_INT.pcc",
            ["human_female_2_ss"] = "BIOA_ICE20_06_DSG_LOC_INT.pcc",
            ["turian_ss"] = "BIOA_ICE20_06_DSG_LOC_INT.pcc",
            ["asari_ss"] = "BIOA_UNC90_02_DSG_LOC_INT.pcc",
            ["krogan_ss"] = "BIOA_UNC90_02_DSG_LOC_INT.pcc",
            ["salarian_ss"] = "BIOA_UNC90_02_DSG_LOC_INT.pcc",
            ["geth_ss"] = "BIOA_ICE50_04_DSG_LOC_INT.pcc",
            ["small_rachni_ss"] = "BIOA_ICE50_04_DSG_LOC_INT.pcc",
            ["geth_destroyer_ss"] = "BIOA_ICE50_08_DSG_LOC_INT.pcc",
            ["geth_juggernaut_ss"] = "BIOA_ICE50_08_DSG_LOC_INT.pcc",
            ["geth_stalker_ss"] = "BIOA_ICE50_08_DSG_LOC_INT.pcc",
            ["creeper_ss"] = "BIOA_UNC80_02_DSG_LOC_INT.pcc",
        };

        private const string NexxusMod = "DLC_MOD_GlobalPlot1";

        private static readonly Enemy[] NexxusEnemies =
        [
            new("Nexxus Soldier (elite)", "BIOA_ICE25_02_DSG.pcc", "BioPawn_50") { Mod = NexxusMod },
            new("Nexxus Commander", "BIOA_WAR20_16_DSG.pcc", "BioPawn_50") { Mod = NexxusMod },
            new("Nexxus Soldier (assault)", "BIOA_UNC92_01_DSG.pcc", "BioPawn_10") { CustomType = new(NexxusMod, "BIOA_ICE20_14_DSG.pcc", "gbl01_nexxusoldier", 3) },
            new("Nexxus Sniper (female)", "BIOA_ICE20_06_DSG.pcc", "BioPawn_11") { CustomType = new(NexxusMod, "BIOA_ICE20_14_DSG.pcc", "gbl01_nexxus_sniperF", 3) },
            new("Nexxus Engineer", "BIOA_ICE20_06_DSG.pcc", "BioPawn_2") { CustomType = new(NexxusMod, "BIOA_ICE20_14_DSG.pcc", "gbl01_nexxusengineerM", 3) },
        ];

        /// <summary>
        /// Everything that can be added, with enemies from the user's mod first if it's installed
        /// </summary>
        public static IEnumerable<Enemy> GetEnemies() =>
            LE1Directory.DLCPath is string dlcPath && Directory.Exists(Path.Combine(dlcPath, NexxusMod)) ? NexxusEnemies.Concat(Enemies) : Enemies;

        public static readonly Enemy[] Enemies =
        [
            new("Geth Trooper", "BIOA_ICE50_04_DSG.pcc", "BioPawn_0"),
            new("Geth Shock Trooper", "BIOA_ICE50_04_DSG.pcc", "BioPawn_11"),
            new("Geth Destroyer", "BIOA_ICE50_08_DSG.pcc", "BioPawn_10"),
            new("Geth Juggernaut", "BIOA_ICE50_01_DSG.pcc", "BioPawn_4"),
            new("Geth Sniper", "BIOA_WAR20_01_DSG.pcc", "BioPawn_5"),
            new("Geth Armature", "BIOA_WAR50_02_DSG.pcc", "BioPawn_15"),
            new("Krogan Warrior", "BIOA_JUG80_08_DSG.pcc", "BioPawn_6"),
            new("Krogan Warlord", "BIOA_JUG80_08_DSG.pcc", "BioPawn_5"),
            new("Rachni Soldier", "BIOA_UNC24_02_DSG.pcc", "BioPawn_10"),
            new("Rachni Worker", "BIOA_UNC24_02_DSG.pcc", "BioPawn_11"),
            new("Husk", "BIOA_END20_02_DSG.pcc", "BioPawn_4"),
            new("Thorian Creeper", "BIOA_UNC80_02_DSG.pcc", "BioPawn_0"),
            new("ERCS Guard", "BIOA_ICE20_06_DSG.pcc", "BioPawn_4"),
            new("ERCS Guard (turian)", "BIOA_ICE20_06_DSG.pcc", "BioPawn_0"),
            new("ERCS Engineer", "BIOA_ICE20_06_DSG.pcc", "BioPawn_2"),
            new("Mercenary (turian)", "BIOA_UNC13_02_DSG.pcc", "BioPawn_3"),
            new("Mercenary (krogan)", "BIOA_UNC13_02_DSG.pcc", "BioPawn_0"),
            new("Mercenary Sniper (turian)", "BIOA_UNC13_02_DSG.pcc", "BioPawn_7"),
            new("Pirate (human)", "BIOA_UNC90_02_DSG.pcc", "BioPawn_15"),
            new("Pirate (female, elite)", "BIOA_UNC90_02_DSG.pcc", "BioPawn_23"),
            new("Pirate (turian, elite)", "BIOA_UNC90_02_DSG.pcc", "BioPawn_16"),
            new("Pirate (krogan, elite)", "BIOA_UNC90_02_DSG.pcc", "BioPawn_20"),
            new("Pirate Sniper (salarian)", "BIOA_UNC90_02_DSG.pcc", "BioPawn_17"),
            new("Asari Slaver", "BIOA_UNC90_02_DSG.pcc", "BioPawn_29"),
            new("Salarian Soldier", "BIOA_JUG20_08_DSG.pcc", "BioPawn_7"),
            new("Cerberus Commando", "BIOA_UNC92_01_DSG.pcc", "BioPawn_10"),
            new("Cerberus Sniper", "BIOA_UNC92_01_DSG.pcc", "BioPawn_6"),
            new("Cerberus Technician", "BIOA_UNC92_01_DSG.pcc", "BioPawn_7"),
        ];

        /// <summary>
        /// Puts enemies in the level at a path node. When there's more than one, the others go on the closest linked nodes.
        /// </summary>
        public static Result PlaceDirectly(ExportEntry node, Enemy enemy, int count)
        {
            IMEPackage pcc = node.FileRef;
            List<ExportEntry> spots = FindSpots(node, count);
            using var source = new Source(enemy, pcc);

            ExportEntry squad = GetSquad(node, source);
            ExportEntry firstPawn = null;
            var added = new List<ExportEntry>();
            foreach (ExportEntry spot in spots)
            {
                ExportEntry pawn = firstPawn is null ? source.PortPawn() : EntryCloner.CloneTree(firstPawn);
                firstPawn ??= pawn;

                PropertyCollection props = pawn.GetProperties();
                props.AddOrReplaceProp(CommonStructs.Vector3Prop(PathDrawing.GetLocation(spot) + new Vector3(0, 0, source.HeightAbove(spot)), "Location"));
                props.AddOrReplaceProp(CommonStructs.RotatorProp(0, GetYaw(spot), 0, "Rotation"));
                pawn.WriteProperties(props);

                GetBehavior(pawn).WriteProperty(new ObjectProperty(squad, "Squad"));
                added.Add(pawn);
            }
            AddToLevel(pcc, added);
            source.AddVoice(GetBehavior(firstPawn).GetProperty<ObjectProperty>("m_oActorType")?.ResolveToEntry(pcc) as ExportEntry);
            return new Result(added, source.Problems);
        }

        /// <summary>
        /// Adds a Kismet sequence that spawns enemies at a path node. When there's more than one, the others spawn on the closest linked nodes.
        /// </summary>
        public static Result AddSpawner(ExportEntry node, Enemy enemy, int count, SpawnTrigger trigger, string remoteEventName = null)
        {
            IMEPackage pcc = node.FileRef;
            ExportEntry mainSequence = pcc.Exports.FirstOrDefault(exp => exp.ClassName == "Sequence" && exp.Parent?.ClassName == "Level") ??
                                       throw new InvalidOperationException("This file has no Kismet sequence to add a spawner to.");
            List<ExportEntry> spots = FindSpots(node, count);
            using var source = new Source(enemy, pcc);
            PackageCache cache = source.Cache;

            // Do this first, as it's the only part that can fail because of the game's files
            IEntry factoryClass = GetFactoryClass(pcc, cache);
            ExportEntry squad = GetSquad(node, source);

            ExportEntry actorType = source.Port(source.ActorType, null);
            source.AddVoice(actorType);
            // The game finds a spawned enemy's body and animations by name, so they have to be in memory. Referencing them here keeps them loaded.
            List<IEntry> assets = source.GetAssets().Select(asset => (IEntry)(source.GetCustomArmor(asset) ?? source.Port(asset, null))).Distinct().ToList();

            ExportEntry sequence = SequenceObjectCreator.CreateSequence(mainSequence, $"Spawn_{new string(enemy.Name.Where(char.IsAsciiLetterOrDigit).ToArray())}", cache);

            var spawner = new ExportEntry(pcc, sequence, pcc.GetNextIndexedName(FactoryClassName), properties: FactoryProperties(pcc, source.HeightAbove(node))) { Class = factoryClass };
            pcc.AddExport(spawner);
            KismetHelper.AddObjectToSequence(spawner, sequence);
            SetPosition(spawner, 300, 0);

            ExportEntry Variable(ExportEntry value, int x, int y, string comment = null)
            {
                ExportEntry variable = SequenceObjectCreator.CreateSequenceObject(sequence, "SeqVar_Object", cache);
                if (value is not null) variable.WriteProperty(new ObjectProperty(value, "ObjValue"));
                if (comment is not null) KismetHelper.SetComment(variable, comment);
                SetPosition(variable, x, y);
                return variable;
            }

            ExportEntry squadVariable = Variable(squad, 450, 200, "The squad they join");
            KismetHelper.CreateVariableLink(spawner, "Enemy Type", Variable(actorType, 100, 200, enemy.Name));
            KismetHelper.CreateVariableLink(spawner, "Squad", squadVariable);

            ExportEntry join = SequenceObjectCreator.CreateSequenceObject(sequence, "BioSeqAct_AddToParty", cache);
            join.WriteProperty(new BoolProperty(false, "m_bShouldFollowLeader"));
            SetPosition(join, 700, 0);
            ExportEntry classify = SequenceObjectCreator.CreateSequenceObject(sequence, "BioSeqAct_SetClassification", cache);
            classify.WriteProperty(new EnumProperty("BPC_Combat", "EBioPawnClassification", pcc.Game, "Classification"));
            SetPosition(classify, 1000, 0);

            KismetHelper.CreateOutputLink(spawner, "Spawned", join);
            KismetHelper.CreateOutputLink(join, "Out", classify);
            KismetHelper.CreateVariableLink(join, "Leader", squadVariable);
            for (int i = 0; i < spots.Count; i++)
            {
                KismetHelper.CreateVariableLink(spawner, "Spawn Point", Variable(spots[i], 100, 350 + i * 150, "Spawn point"));
                ExportEntry spawned = Variable(null, 700, 350 + i * 150, "The enemy, once it has spawned");
                KismetHelper.CreateVariableLink(spawner, "Spawned", spawned);
                KismetHelper.CreateVariableLink(join, "Follower", spawned);
                KismetHelper.CreateVariableLink(classify, "Pawn", spawned);
            }
            for (int i = 0; i < assets.Count; i++)
            {
                if (assets[i] is ExportEntry asset)
                {
                    Variable(asset, 100 + i % 6 * 200, 500 + spots.Count * 150 + i / 6 * 150, i == 0 ? "These keep the enemy's body and animations loaded. Don't delete them." : null);
                }
            }

            var added = new List<ExportEntry> { sequence };
            ExportEntry seqEvent;
            switch (trigger)
            {
                case SpawnTrigger.PlayerNearby:
                    ExportEntry triggerActor = CreateTrigger(pcc, PathDrawing.GetLocation(node), cache, source.Problems);
                    AddToLevel(pcc, [triggerActor]);
                    added.Add(triggerActor);
                    seqEvent = SequenceObjectCreator.CreateSequenceObject(sequence, "SeqEvent_Touch", cache);
                    seqEvent.WriteProperty(new ObjectProperty(triggerActor, "Originator"));
                    KismetHelper.CreateOutputLink(seqEvent, "Touched", spawner);
                    break;
                case SpawnTrigger.LevelLoaded:
                    seqEvent = SequenceObjectCreator.CreateSequenceObject(sequence, "SeqEvent_LevelLoaded", cache);
                    KismetHelper.CreateOutputLink(seqEvent, "Loaded and Visible", spawner);
                    break;
                default:
                    seqEvent = SequenceObjectCreator.CreateSequenceObject(sequence, "SeqEvent_RemoteEvent", cache);
                    seqEvent.WriteProperty(new NameProperty(remoteEventName, "EventName"));
                    KismetHelper.CreateOutputLink(seqEvent, "Out", spawner);
                    break;
            }
            SetPosition(seqEvent, 0, 0);
            return new Result(added, source.Problems);
        }

        #region Level
        private static ExportEntry GetLevel(IMEPackage pcc) => pcc.Exports.First(exp => exp.ClassName == "Level");

        private static ExportEntry GetBehavior(ExportEntry pawn) => pawn.GetProperty<ObjectProperty>("m_oBehavior")?.ResolveToEntry(pawn.FileRef) as ExportEntry;

        private static void AddToLevel(IMEPackage pcc, IEnumerable<ExportEntry> actors)
        {
            ExportEntry levelExport = GetLevel(pcc);
            var level = levelExport.GetBinaryData<Level>();
            level.Actors.AddRange(actors.Select(actor => actor.UIndex));
            levelExport.WriteBinary(level);
        }

        private static int GetYaw(ExportEntry actor) => actor.GetProperty<StructProperty>("Rotation")?.GetProp<IntProperty>("Yaw")?.Value ?? 0;

        /// <summary>
        /// The clicked node, then the closest nodes that can be walked to from it. Skips anywhere a pawn is already standing.
        /// </summary>
        private static List<ExportEntry> FindSpots(ExportEntry node, int count)
        {
            IMEPackage pcc = node.FileRef;
            Vector3 start = PathDrawing.GetLocation(node);
            HashSet<int> placedActors = GetLevel(pcc).GetBinaryData<Level>().Actors.ToHashSet();
            List<Vector3> taken = pcc.Exports.Where(exp => exp.ClassName == "BioPawn" && placedActors.Contains(exp.UIndex)).Select(PathDrawing.GetLocation).ToList();

            IEnumerable<ExportEntry> candidates = GetNetwork(node).Where(exp => exp.ClassName == "PathNode" || exp == node)
                                                                  .OrderBy(exp => Vector3.Distance(PathDrawing.GetLocation(exp), start));
            var spots = new List<ExportEntry>();
            foreach (ExportEntry candidate in candidates)
            {
                Vector3 location = PathDrawing.GetLocation(candidate);
                if (taken.Any(other => MathF.Abs(other.Z - location.Z) < 150 && Vector2.Distance(new Vector2(other.X, other.Y), new Vector2(location.X, location.Y)) < 120)) continue;
                spots.Add(candidate);
                taken.Add(location);
                if (spots.Count == count) return spots;
            }
            throw new InvalidOperationException(spots.Count == 0
                ? "There's already someone standing at every path node here."
                : $"There's only room for {spots.Count} here. Draw more path nodes, or add fewer enemies.");
        }

        /// <summary>
        /// Every navigation point that can be reached from this one, by following the links.
        /// </summary>
        private static List<ExportEntry> GetNetwork(ExportEntry node)
        {
            IMEPackage pcc = node.FileRef;
            var found = new HashSet<int> { node.UIndex };
            var network = new List<ExportEntry> { node };
            for (int i = 0; i < network.Count; i++)
            {
                var pathList = network[i].GetProperty<ArrayProperty<ObjectProperty>>("PathList");
                if (pathList is null) continue;
                foreach (ObjectProperty specProp in pathList)
                {
                    if (!pcc.TryGetUExport(specProp.Value, out ExportEntry spec)) continue;
                    PropertyCollection end = spec.GetProperty<StructProperty>("End")?.Properties;
                    int endIndex = (end?.GetProp<ObjectProperty>("Actor") ?? end?.GetProp<ObjectProperty>("Nav"))?.Value ?? 0;
                    if (pcc.TryGetUExport(endIndex, out ExportEntry endNode) && found.Add(endIndex))
                    {
                        network.Add(endNode);
                    }
                }
            }
            return network;
        }

        /// <summary>
        /// Gets the squad all added enemies share, making it if needed. It's given every reachable navigation point, which are the only ones the AI may use.
        /// </summary>
        private static ExportEntry GetSquad(ExportEntry node, Source source)
        {
            IMEPackage pcc = node.FileRef;
            HashSet<int> placedActors = GetLevel(pcc).GetBinaryData<Level>().Actors.ToHashSet();
            List<ExportEntry> network = GetNetwork(node).Where(PathDrawing.IsNavNode).ToList();
            // The first version of this wrote the wrong enum name here
            foreach (ExportEntry old in pcc.Exports.Where(exp => exp.ClassName == "BioSquadCombat" && exp.GetProperty<EnumProperty>("AgitationLevel")?.EnumType.Name == "EAgitationState"))
            {
                old.WriteProperty(new EnumProperty(old.GetProperty<EnumProperty>("AgitationLevel").Value, "eAgitationLevel", pcc.Game, "AgitationLevel"));
            }

            ExportEntry squad = null;
            foreach (ExportEntry existing in pcc.Exports.Where(exp => exp.ClassName == "BioSquadCombat" && placedActors.Contains(exp.UIndex)
                                                                      && exp.GetProperty<NameProperty>("Tag")?.Value.Name == SquadTag))
            {
                // Areas that aren't linked to each other get their own squad
                HashSet<int> playpen = existing.GetBinaryData<BioSquadCombat>().EntryGuidNumPairs.Select(pair => pair.Entry).ToHashSet();
                if (network.Any(exp => playpen.Contains(exp.UIndex)))
                {
                    squad = existing;
                    break;
                }
            }
            var playpenBinary = new BioSquadCombat
            {
                EntryGuidNumPairs = network.Select(exp => new EntryGuidNumPair
                {
                    Entry = exp.UIndex,
                    GUID = CommonStructs.GetGuid(exp.GetProperty<StructProperty>("NavGuid"))
                }).ToArray()
            };
            if (squad is not null)
            {
                // Just give it any paths that were drawn since. The rest might have been edited
                squad.WriteBinary(playpenBinary);
                return squad;
            }

            squad = source.Port(source.Squad, GetLevel(pcc));
            AddToLevel(pcc, [squad]);
            PropertyCollection props =
            [
                new EnumProperty("AS_High", "eAgitationLevel", pcc.Game, "AgitationLevel"),
                CommonStructs.Vector3Prop(PathDrawing.GetLocation(node), "Location"),
                new NameProperty(SquadTag, "Tag")
            ];
            if (network.Any(exp => exp.ClassName == "CoverLink"))
            {
                props.Add(new BoolProperty(true, "m_bHasCover"));
            }
            squad.WritePropertiesAndBinary(props, playpenBinary);
            return squad;
        }

        private static ExportEntry CreateTrigger(IMEPackage pcc, Vector3 location, PackageCache cache, List<string> problems)
        {
            using IMEPackage triggerPcc = OpenGameFile(TriggerFile);
            ExportEntry template = triggerPcc.Exports.First(exp => exp.ClassName == "BioTrigger" && exp.ObjectName.Instanced == TriggerName);
            ExportEntry trigger = Port(template, pcc, GetLevel(pcc), cache, problems);
            trigger.WriteProperty(CommonStructs.Vector3Prop(location, "Location"));
            trigger.WriteProperty(new NameProperty("LEX_SpawnTrigger", "Tag"));
            var cylinder = (ExportEntry)trigger.GetProperty<ObjectProperty>("CylinderComponent").ResolveToEntry(pcc);
            cylinder.WriteProperty(new FloatProperty(1200, "CollisionRadius"));
            cylinder.WriteProperty(new FloatProperty(200, "CollisionHeight"));
            return trigger;
        }
        #endregion

        #region Kismet
        private static void SetPosition(ExportEntry seqObj, int x, int y)
        {
            seqObj.WriteProperty(new IntProperty(x, "ObjPosX"));
            seqObj.WriteProperty(new IntProperty(y, "ObjPosY"));
        }

        /// <summary>
        /// The game's own actor factories don't put what they spawn in a squad, and enemies need one to fight. This spawns them the way the Pinnacle Station DLC does: owned by the squad.
        /// </summary>
        private const string FactoryScript = $$"""
            Class {{FactoryClassName}} extends SequenceAction;

            var({{FactoryClassName}}) float SpawnHeight;

            public function Activated()
            {
                local array<Object> Types;
                local array<Object> Squads;
                local array<Object> Points;
                local Actor Point;
                local BioBaseSquad EnemySquad;
                local BioPawn Enemy;
                local Vector Spot;
                local int I;
                local int J;

                OutputLinks[0].bHasImpulse = FALSE;
                OutputLinks[1].bHasImpulse = FALSE;
                GetObjectVars(Types, "Enemy Type");
                GetObjectVars(Squads, "Squad");
                GetObjectVars(Points, "Spawn Point");
                if (Types.Length > 0 && Squads.Length > 0)
                {
                    EnemySquad = BioBaseSquad(Squads[0]);
                    for (I = 0; I < Points.Length; I++)
                    {
                        Point = Actor(Points[I]);
                        if (Point == None)
                        {
                            continue;
                        }
                        Spot = Point.Location;
                        Spot.Z += SpawnHeight;
                        Enemy = BioPawn(GetWorldInfo().Spawn(Class'BioPawn', EnemySquad, , Spot, Point.Rotation, , Types[0], FALSE, TRUE));
                        if (Enemy == None)
                        {
                            continue;
                        }
                        OutputLinks[0].bHasImpulse = TRUE;
                        for (J = 0; J < VariableLinks.Length; J++)
                        {
                            if (VariableLinks[J].LinkDesc == "Spawned" && I < VariableLinks[J].LinkedVariables.Length)
                            {
                                SeqVar_Object(VariableLinks[J].LinkedVariables[I]).SetObjectValue(Enemy);
                            }
                        }
                    }
                }
                if (!OutputLinks[0].bHasImpulse)
                {
                    OutputLinks[1].bHasImpulse = TRUE;
                }
            }

            defaultproperties
            {
                bCallHandler = FALSE
                bManualHandleOutputs = TRUE
            }
            """;

        private static IEntry GetFactoryClass(IMEPackage pcc, PackageCache cache)
        {
            if (pcc.FindExport(FactoryClassName, "Class") is ExportEntry existing) return existing;

            var options = new UnrealScriptOptionsPackage { Cache = cache };
            var lib = new FileLib(pcc);
            if (!lib.Initialize(options))
            {
                throw new InvalidOperationException($"Couldn't read the game's scripts:\n{string.Join("\n", lib.InitializationLog.AllErrors)}");
            }
            (_, MessageLog log) = UnrealScriptCompiler.CompileClass(pcc, FactoryScript, lib, options);
            if (log.HasErrors)
            {
                throw new InvalidOperationException($"Couldn't add the spawner script:\n{string.Join("\n", log.AllErrors)}");
            }
            return pcc.FindExport(FactoryClassName, "Class");
        }

        private static PropertyCollection FactoryProperties(IMEPackage pcc, float spawnHeight)
        {
            IEntry seqVarObject = pcc.GetEntryOrAddImport("Engine.SeqVar_Object", "Class");
            StructProperty Input(string name) => new("SeqOpInputLink",
            [
                new StrProperty(name, "LinkDesc"),
                new NameProperty("None", "LinkAction"),
                new ObjectProperty(0, "LinkedOp"),
                new FloatProperty(0, "ActivateDelay"),
                new BoolProperty(false, "bHasImpulse"),
                new BoolProperty(false, "bDisabled")
            ]);
            StructProperty Output(string name) => new("SeqOpOutputLink",
            [
                new ArrayProperty<StructProperty>("Links"),
                new StrProperty(name, "LinkDesc"),
                new NameProperty("None", "LinkAction"),
                new ObjectProperty(0, "LinkedOp"),
                new FloatProperty(0, "ActivateDelay"),
                new BoolProperty(false, "bHasImpulse"),
                new BoolProperty(false, "bDisabled")
            ]);
            StructProperty Variable(string name, bool writeable = false) => new("SeqVarLink",
            [
                new ArrayProperty<ObjectProperty>("LinkedVariables"),
                new StrProperty(name, "LinkDesc"),
                new ObjectProperty(seqVarObject, "ExpectedType"),
                new NameProperty("None", "LinkVar"),
                new NameProperty("None", "PropertyName"),
                new IntProperty(writeable ? 0 : 1, "MinVars"),
                new IntProperty(255, "MaxVars"),
                new BoolProperty(writeable, "bWriteable")
            ]);
            return
            [
                new FloatProperty(spawnHeight, "SpawnHeight"),
                new ArrayProperty<StructProperty>([Input("Spawn")], "InputLinks"),
                new ArrayProperty<StructProperty>([Output("Spawned"), Output("Failed")], "OutputLinks"),
                new ArrayProperty<StructProperty>([Variable("Enemy Type"), Variable("Squad"), Variable("Spawn Point"), Variable("Spawned", true)], "VariableLinks"),
                new IntProperty(1, "ObjInstanceVersion")
            ];
        }
        #endregion

        #region Copying from the game
        // Always from disk, as the opened package gets changed before copying from it
        private static IMEPackage OpenGameFile(string fileName, string mod = null)
        {
            string path = mod is null ? Path.Combine(LE1Directory.CookedPCPath, fileName) : Path.Combine(LE1Directory.DLCPath, mod, "CookedPCConsole", fileName);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Couldn't find {fileName} in {mod ?? "the game's files"}. Check that LEX knows where LE1 is installed.");
            }
            return MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
        }

        private static ExportEntry Port(ExportEntry source, IMEPackage pcc, ExportEntry parent, PackageCache cache, List<string> problems)
        {
            // Assets are shared, so use the one that's there if there is one
            if (parent is null && pcc.FindExport(source.InstancedFullPath) is ExportEntry existing) return existing;

            // Actors aren't. Give it an unused name first, as one with the same name would get merged with the one that's there
            if (parent is not null) source.ObjectName = pcc.GetNextIndexedName(source.ObjectName.Name);

            // Things the level can't get from files that are always loaded get copied in, including voices from the LOC files. Otherwise they'd be missing in game.
            var options = new RelinkerOptionsPackage(cache) { PortImportsMemorySafe = true, PortLocalizationImportsMemorySafe = true };
            EntryImporter.ImportAndRelinkEntries(EntryImporter.PortingOption.CloneTreeAsChild, source, pcc, parent ?? EntryExporter.PortParents(source, pcc, customROP: options), true, options, out IEntry ported);
            problems.AddRange(options.RelinkReport.Select(problem => problem.Message));
            return (ExportEntry)ported;
        }

        /// <summary>
        /// The enemy that's being copied
        /// </summary>
        private sealed class Source : IDisposable
        {
            private readonly IMEPackage SourcePcc;
            private readonly IMEPackage TargetPcc;
            private readonly List<IMEPackage> OtherPackages = [];
            private readonly ModActorType CustomType;
            private readonly float HalfHeight;
            public readonly PackageCache Cache = new();
            public readonly List<string> Problems = [];
            public readonly ExportEntry Pawn;
            public readonly ExportEntry Squad;
            public readonly ExportEntry ActorType;

            public Source(Enemy enemy, IMEPackage target)
            {
                TargetPcc = target;
                CustomType = enemy.CustomType;
                SourcePcc = OpenGameFile(enemy.File, enemy.Mod);
                Pawn = SourcePcc.Exports.FirstOrDefault(exp => exp.ClassName == "BioPawn" && exp.ObjectName.Instanced == enemy.Pawn && exp.Parent?.ClassName == "Level");
                ExportEntry behavior = Pawn is null ? null : GetBehavior(Pawn);
                Squad = behavior?.GetProperty<ObjectProperty>("Squad")?.ResolveToEntry(SourcePcc) as ExportEntry;
                ActorType = behavior?.GetProperty<ObjectProperty>("m_oActorType")?.ResolveToEntry(SourcePcc) as ExportEntry;
                if (ActorType is null)
                {
                    throw new InvalidOperationException($"{enemy.File} doesn't have the {enemy.Name} in it. Was the file changed?");
                }
                if (Squad is null)
                {
                    // It isn't in a squad where it's from, so use a vanilla one
                    Squad = Open(SquadFile).Exports.First(exp => exp.ClassName == "BioSquadCombat");
                }
                if (CustomType is not null)
                {
                    IMEPackage typePcc = Open(CustomType.File, CustomType.Mod);
                    IEntry challengeTable = ActorType.GetProperty<ObjectProperty>("m_tblChallenge")?.ResolveToEntry(SourcePcc);
                    ActorType = typePcc.Exports.FirstOrDefault(exp => exp.ClassName == "BioPawnChallengeScaledType" && exp.ObjectName.Name.CaseInsensitiveEquals(CustomType.ActorType)) ??
                                throw new InvalidOperationException($"{CustomType.File} doesn't have {CustomType.ActorType} in it anymore.");
                    // Every vanilla enemy has this table, which scales it to the player's level
                    if (ActorType.GetProperty<ObjectProperty>("m_tblChallenge") is null && challengeTable is not null && typePcc.FindEntry(challengeTable.InstancedFullPath) is IEntry table)
                    {
                        ActorType.WriteProperty(new ObjectProperty(table, "m_tblChallenge"));
                    }
                    behavior.RemoveProperty("m_oActorType"); // PortPawn gives it the custom one
                }

                var cylinder = Pawn.GetProperty<ObjectProperty>("CylinderComponent")?.ResolveToEntry(SourcePcc) as ExportEntry;
                HalfHeight = cylinder?.GetProperty<FloatProperty>("CollisionHeight")?.Value ?? 90;
                Clean();
            }

            private IMEPackage Open(string file, string mod = null)
            {
                IMEPackage package = OpenGameFile(file, mod);
                OtherPackages.Add(package);
                return package;
            }

            /// <summary>
            /// Cuts the pawn's ties to the level it's from, so nothing else from there comes with it
            /// </summary>
            private void Clean()
            {
                foreach (ExportEntry export in Pawn.GetAllDescendants().OfType<ExportEntry>().Prepend(Pawn).ToList())
                {
                    PropertyCollection props = export.GetProperties();
                    foreach (Property prop in props.ToList())
                    {
                        if (prop is ObjectProperty obj && IsFromLevel(obj.Value))
                        {
                            props.Remove(prop);
                        }
                        else if (prop is ArrayProperty<ObjectProperty> array)
                        {
                            for (int i = array.Count - 1; i >= 0; i--)
                            {
                                if (IsFromLevel(array[i].Value)) array.RemoveAt(i);
                            }
                        }
                    }
                    if (export == Pawn)
                    {
                        // Some are hidden until that level's Kismet shows them
                        foreach (string name in new[] { "bHidden", "bCollideActors", "GeneratedEvents", "LinkedEvents", "Attached", "Touching", "UniqueTag", "Group" })
                        {
                            props.RemoveNamedProperty(name);
                        }
                    }
                    export.WriteProperties(props);
                }
                Squad.WritePropertiesAndBinary(new PropertyCollection(), new BioSquadCombat { EntryGuidNumPairs = [] });
            }

            private bool IsFromLevel(int uIndex)
            {
                IEntry entry = SourcePcc.GetEntry(uIndex);
                if (entry is null || entry == Pawn || entry.IsDescendantOf(Pawn)) return false;
                return entry.GetRootName() == "TheWorld";
            }

            /// <summary>
            /// The meshes, materials and animations the pawn uses
            /// </summary>
            public List<ExportEntry> GetAssets()
            {
                var assets = new List<ExportEntry>();
                void Add(int uIndex)
                {
                    if (SourcePcc.TryGetUExport(uIndex, out ExportEntry export) && export.GetRootName() != "TheWorld" && export != ActorType && !assets.Contains(export))
                    {
                        assets.Add(export);
                    }
                }
                void AddFrom(IEnumerable<Property> props)
                {
                    foreach (Property prop in props)
                    {
                        switch (prop)
                        {
                            case ObjectProperty obj: Add(obj.Value); break;
                            case StructProperty structProp: AddFrom(structProp.Properties); break;
                            case ArrayPropertyBase array: AddFrom(array.Properties); break;
                        }
                    }
                }
                foreach (ExportEntry export in Pawn.GetAllDescendants().OfType<ExportEntry>().Prepend(Pawn))
                {
                    AddFrom(export.GetProperties());
                    ObjectBinary.From(export)?.GetUIndexes(SourcePcc.Game).ForEach(Add);
                }
                return assets;
            }

            /// <summary>
            /// How far from the node's height the middle of the enemy should be, for its feet to be on the floor
            /// </summary>
            public float HeightAbove(ExportEntry spot)
            {
                float floor = spot.ClassName == "CoverLink" ? -62 : -104;
                return floor + HalfHeight + 5;
            }

            public ExportEntry Port(ExportEntry source, ExportEntry parent) => EnemyPlacer.Port(source, TargetPcc, parent, Cache, Problems);

            public ExportEntry PortPawn()
            {
                ExportEntry pawn = Port(Pawn, GetLevel(TargetPcc));
                if (CustomType is not null)
                {
                    GetBehavior(pawn).WriteProperty(new ObjectProperty(Port(ActorType, null), "m_oActorType"));
                    pawn.WriteProperty(new NameProperty(CustomType.ActorType, "Tag"));
                    foreach (ExportEntry material in pawn.GetAllDescendants().OfType<ExportEntry>().Where(exp => exp.ClassName == "BioMaterialInstanceConstant").ToList())
                    {
                        if (GetCustomArmor(material.GetProperty<ObjectProperty>("Parent")?.ResolveToEntry(TargetPcc)) is ExportEntry armor)
                        {
                            material.WriteProperty(new ObjectProperty(armor, "Parent"));
                        }
                    }
                }
                return pawn;
            }

            /// <summary>
            /// Voices are normally in a level's LOC file. When this level's doesn't have the one the enemy uses, adds it to the level itself, as the enemy would be silent.
            /// </summary>
            public void AddVoice(ExportEntry actorType)
            {
                if (actorType?.GetProperty<ObjectProperty>("m_pSndSetVOPkg")?.ResolveToEntry(TargetPcc) is not ImportEntry voice || voice.Parent is not ImportEntry voicePackage) return;
                if (EntryImporter.ResolveImport(voice, Cache) is not null) return;

                string name = voicePackage.ObjectName.Instanced;
                ExportEntry newVoice = VoiceFiles.TryGetValue(name, out string voiceFile) ? Open(voiceFile).FindExport(voice.InstancedFullPath) : null;
                if (newVoice is null)
                {
                    Problems.Add($"Couldn't find the voice {name}, so it won't make any noise.");
                    return;
                }

                // Get the imports out of the way, so that it doesn't just use those
                voice.ObjectName = $"{voice.ObjectName.Name}_Unused";
                voicePackage.ObjectName = $"{voicePackage.ObjectName.Name}_Unused";
                ExportEntry ported = Port(newVoice, null);
                Relinker.RepointObject(voice, ported);
                EntryPruner.TrashEntries(TargetPcc, [voice, voicePackage]);
            }

            /// <summary>
            /// If this is the vanilla enemy's armor or helmet material, returns the one the custom type uses in its place
            /// </summary>
            public ExportEntry GetCustomArmor(IEntry material)
            {
                if (CustomType is null || material is null) return null;
                Match match = Regex.Match(material.InstancedFullPath, @"^((\w+_(?:ARM|HGR)_\w+_R)\.\w+\.\w+_(?:ARM|HGR)_\w+_MAT_)\d+a$", RegexOptions.IgnoreCase);
                if (!match.Success) return null;

                string path = $"{match.Groups[1].Value}{CustomType.ArmorMaterial}a";
                if (TargetPcc.FindExport(path) is ExportEntry existing) return existing;

                string assetFile = match.Groups[2].Value;
                IMEPackage assetPcc = OtherPackages.FirstOrDefault(package => package.FileNameNoExtension.CaseInsensitiveEquals(assetFile));
                if (assetPcc is null)
                {
                    assetPcc = Open($"{assetFile}.pcc");
                    EntryExporter.PrepareGlobalFileForPorting(assetPcc, assetFile);
                }
                if (assetPcc.FindExport(path) is ExportEntry armor) return Port(armor, null);
                Problems.Add($"Couldn't find {path}, so it has the wrong armor color.");
                return null;
            }

            public void Dispose()
            {
                SourcePcc.Dispose();
                OtherPackages.ForEach(package => package.Dispose());
                Cache.Dispose();
            }
        }
        #endregion
    }
}
