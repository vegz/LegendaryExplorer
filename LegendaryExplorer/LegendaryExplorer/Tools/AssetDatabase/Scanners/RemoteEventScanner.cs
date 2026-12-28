using System;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.AssetDatabase.Scanners
{
    /// <summary>
    /// Finds Kismet remote events: the events that listen for a name (SeqEvent_RemoteEvent and game subclasses)
    /// and the actions that fire it (SeqAct_ActivateRemoteEvent and game subclasses).
    /// </summary>
    internal class RemoteEventScanner : AssetScanner
    {
        public RemoteEventScanner() : base()
        {
        }

        public override void ScanExport(ExportScanInfo e, ConcurrentAssetDB db, AssetDBScanOptions options)
        {
            if (e.IsDefault) return;

            bool isActivator;
            if (e.ClassName.EndsWith("ActivateRemoteEvent", StringComparison.OrdinalIgnoreCase))
                isActivator = true;
            else if (e.ClassName.EndsWith("SeqEvent_RemoteEvent", StringComparison.OrdinalIgnoreCase)
                     || e.ClassName.EndsWith("SeqEvt_RemoteEvent", StringComparison.OrdinalIgnoreCase))
                isActivator = false;
            else
                return;

            // Unset means the class default; leave those out rather than guess the name
            if (e.Properties.GetProp<NameProperty>("EventName") is not { } nameProp)
                return;
            string eventName = nameProp.Value.Instanced;
            if (string.IsNullOrWhiteSpace(eventName) || eventName == "None")
                return;

            var usage = new RemoteEventUsage(e.FileKey, e.Export.UIndex, e.IsMod, isActivator, e.Export.InstancedFullPath);
            RemoteEventRecord record = db.GeneratedRemoteEvents.GetOrAdd(eventName.ToLowerInvariant(), _ => new RemoteEventRecord(eventName, e.IsMod));
            lock (record)
            {
                record.Usages.Add(usage);
            }
        }
    }
}
