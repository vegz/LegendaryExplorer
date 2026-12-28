using System.Threading.Tasks;
using System.Windows;
using LegendaryExplorerCore;
using LegendaryExplorerCore.Packages;

namespace WikiConversationImporter
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // Only LE1 is needed; also finds the Legendary Edition install from the registry
            LegendaryExplorerCoreLib.InitLib(TaskScheduler.FromCurrentSynchronizationContext(),
                packageSavingFailed: message => Dispatcher.Invoke(() =>
                    MessageBox.Show($"Saving the package failed:\n{message}", "Wiki Conversation Importer", MessageBoxButton.OK, MessageBoxImage.Error)),
                objectDBsToLoad: new[] { MEGame.LE1 });
        }
    }
}
