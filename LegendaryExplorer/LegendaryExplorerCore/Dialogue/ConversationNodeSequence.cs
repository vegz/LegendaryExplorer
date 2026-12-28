using System;
using System.Collections.Generic;
using LegendaryExplorerCore.Kismet;
using LegendaryExplorerCore.Matinee;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorerCore.Dialogue
{
    /// <summary>
    /// The Kismet a conversation node needs to play: BioSeqEvt_ConvNode -> SeqAct_Interp (with an InterpData holding a
    /// Conversation group and a VOElements track for the line) -> BioSeqAct_EndCurrentConvNode.
    /// Moved here from the Dialogue Editor's "Create node sequence" experiment so other tools can use it.
    /// </summary>
    public static class ConversationNodeSequence
    {
        /// <summary>
        /// Creates all the sequence objects for one dialogue node. They are NOT added to a sequence:
        /// use <see cref="KismetHelper.AddObjectsToSequence"/> with the returned list.
        /// </summary>
        /// <param name="pcc">Package to create them in.</param>
        /// <param name="nodeID">The node's nExportID.</param>
        /// <param name="convResRefID">The conversation's m_nResRefID.</param>
        /// <param name="strRefID">The node's line string ID (for the VOElements track).</param>
        /// <param name="line">The line's text, for the Interp's comment.</param>
        /// <returns>The created exports.</returns>
        /// <param name="length">Seconds the Interp runs (the line's length).</param>
        /// <param name="cache">Optional: a PackageCache to reuse across many calls (much faster in a package that doesn't have the classes yet).</param>
        public static List<ExportEntry> CreateNodeObjects(IMEPackage pcc, int nodeID, int convResRefID, int strRefID, string line, PackageCache cache = null, float length = 3f)
        {
            cache ??= new PackageCache();
            List<ExportEntry> exports = new();

            // Create ConvNode
            ExportEntry convNode = SequenceObjectCreator.CreateSequenceObject(pcc, "BioSeqEvt_ConvNode", cache);
            PropertyCollection convNodeProps = SequenceObjectCreator.GetSequenceObjectDefaults(pcc, "BioSeqEvt_ConvNode", pcc.Game, cache);
            convNodeProps.AddOrReplaceProp(new IntProperty(nodeID, "m_nNodeID"));
            convNodeProps.AddOrReplaceProp(new IntProperty(convResRefID, "m_nConvResRefID"));
            convNode.WriteProperties(convNodeProps);
            exports.Add(convNode);

            // Create Interp
            line ??= "";
            ExportEntry interp = SequenceObjectCreator.CreateSequenceObject(pcc, "SeqAct_Interp", cache);
            PropertyCollection interpProps = SequenceObjectCreator.GetSequenceObjectDefaults(pcc, "SeqAct_Interp", pcc.Game, cache);
            interpProps.AddOrReplaceProp(new ArrayProperty<StrProperty>("m_aObjComment")
            {
                new StrProperty(line == "No Data" ? "" : line.Length <= 32 ? line : $"{line.AsSpan(0, 29)}...")
            });
            interpProps.AddOrReplaceProp(new BoolProperty(true, "bRewindOnPlay"));
            // Add Conversation variable link
            ArrayProperty<StructProperty> variableLinks = interpProps.GetProp<ArrayProperty<StructProperty>>("VariableLinks");
            PropertyCollection props = GlobalUnrealObjectInfo.getDefaultStructValue(pcc.Game, "SeqVarLink", true, pcc);
            props.AddOrReplaceProp(new StrProperty("Conversation", "LinkDesc"));
            // A new package may not import SeqVar_Object yet
            IEntry seqVarObject = pcc.FindImport("Engine.SeqVar_Object")
                                  ?? EntryImporter.EnsureClassIsInFile(pcc, "SeqVar_Object", new RelinkerOptionsPackage { ImportExportDependencies = true, Cache = cache });
            props.AddOrReplaceProp(new ObjectProperty(seqVarObject.UIndex, "ExpectedType"));
            props.AddOrReplaceProp(new IntProperty(1, "MinVars"));
            props.AddOrReplaceProp(new IntProperty(255, "MaxVars"));
            variableLinks.Add(new StructProperty("SeqVarLink", props));
            interpProps.AddOrReplaceProp(variableLinks);
            interp.WriteProperties(interpProps);
            exports.Add(interp);

            // Create EndCurrentConvNode
            ExportEntry endNode = SequenceObjectCreator.CreateSequenceObject(pcc, "BioSeqAct_EndCurrentConvNode", cache);
            PropertyCollection endNodeProps = SequenceObjectCreator.GetSequenceObjectDefaults(pcc, "BioSeqAct_EndCurrentConvNode", pcc.Game, cache);
            endNode.WriteProperties(endNodeProps);
            exports.Add(endNode);

            // Create InterpData
            ExportEntry interpData = SequenceObjectCreator.CreateSequenceObject(pcc, "InterpData", cache);
            PropertyCollection interpDataProps = SequenceObjectCreator.GetSequenceObjectDefaults(pcc, "InterpData", pcc.Game, cache);
            interpDataProps.AddOrReplaceProp(new FloatProperty(length, "InterpLength"));
            interpData.WriteProperties(interpDataProps);
            // Add Conversation group and VOElements track with its StrRefID
            ExportEntry conversationGroup = MatineeHelper.AddNewGroupToInterpData(interpData, "Conversation");
            ExportEntry voElements = MatineeHelper.AddNewTrackToGroup(conversationGroup, "BioEvtSysTrackVOElements");
            voElements.WriteProperty(new IntProperty(strRefID, "m_nStrRefID"));
            voElements.WriteProperty(new ArrayProperty<StructProperty>("m_aTrackKeys")
            {
                new StructProperty("BioTrackKey", new PropertyCollection()
                {
                    new NameProperty("None", "KeyName"),
                    new FloatProperty(0, "fTime")
                }, "BioTrackKey")
            });

            exports.Add(interpData);

            // Connect elements
            KismetHelper.CreateOutputLink(convNode, "Started", interp, 0);
            KismetHelper.CreateOutputLink(interp, "Completed", endNode, 0);
            KismetHelper.CreateOutputLink(interp, "Reversed", endNode, 0);
            KismetHelper.CreateVariableLink(interp, "Data", interpData);

            return exports;
        }

        /// <summary>
        /// Adds many sequence objects to a sequence at once. Same result as <see cref="KismetHelper.AddObjectsToSequence"/>,
        /// but writes the sequence's SequenceObjects list once instead of once per object.
        /// </summary>
        public static void AddObjectsToSequenceFast(ExportEntry sequence, IReadOnlyList<ExportEntry> objects)
        {
            PropertyCollection seqProps = sequence.GetProperties();
            var seqObjs = seqProps.GetProp<ArrayProperty<ObjectProperty>>("SequenceObjects") ?? new ArrayProperty<ObjectProperty>("SequenceObjects");
            var present = new HashSet<int>();
            foreach (ObjectProperty o in seqObjs)
                present.Add(o.Value);
            foreach (ExportEntry obj in objects)
            {
                if (present.Add(obj.UIndex))
                    seqObjs.Add(new ObjectProperty(obj.UIndex));
            }
            seqProps.AddOrReplaceProp(seqObjs);
            sequence.WriteProperties(seqProps);

            foreach (ExportEntry obj in objects)
            {
                PropertyCollection props = obj.GetProperties();
                props.AddOrReplaceProp(new ObjectProperty(sequence.UIndex, "ParentSequence"));
                props.RemoveNamedProperty("ObjPosX");
                props.RemoveNamedProperty("ObjPosY");
                obj.WriteProperties(props);
                obj.Parent = sequence;
            }
        }
    }
}
