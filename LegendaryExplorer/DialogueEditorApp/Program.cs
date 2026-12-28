using System;

namespace DialogueEditorApp
{
    /// <summary>
    /// Starts Legendary Explorer in Dialogue-Editor-only mode: the same start-up (settings, game paths, TLKs, themes),
    /// then just the Dialogue Editor. Closing it closes the app. A .pcc passed on the command line
    /// (or dropped on DialogueEditor.exe) is opened.
    /// </summary>
    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            LegendaryExplorer.Startup.AppBoot.DialogueEditorOnlyApp = true;
            LegendaryExplorer.App.Main();
        }
    }
}
