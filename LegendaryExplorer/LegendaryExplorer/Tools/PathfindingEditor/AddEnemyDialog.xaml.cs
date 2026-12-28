using System.Linq;
using System.Windows;

namespace LegendaryExplorer.Tools.PathfindingEditor
{
    /// <summary>
    /// Asks which enemy to add, and whether to place it directly or spawn it with an actor factory
    /// </summary>
    public partial class AddEnemyDialog : Window
    {
        // Remembered, as the same kind of enemy often gets added in several places
        private static int LastEnemy;
        private static int LastCount;
        private static bool LastWasFactory;

        public EnemyPlacer.Enemy Enemy => (EnemyPlacer.Enemy)Enemy_ComboBox.SelectedItem;
        public int Count => (int)Count_ComboBox.SelectedItem;
        public bool UseFactory => Factory_RadioButton.IsChecked == true;
        public string RemoteEvent => RemoteEvent_TextBox.Text.Trim();
        public EnemyPlacer.SpawnTrigger Trigger => Nearby_RadioButton.IsChecked == true ? EnemyPlacer.SpawnTrigger.PlayerNearby
            : Loaded_RadioButton.IsChecked == true ? EnemyPlacer.SpawnTrigger.LevelLoaded
            : EnemyPlacer.SpawnTrigger.RemoteEvent;

        public AddEnemyDialog(Window owner)
        {
            InitializeComponent();
            Owner = owner;
            Enemy_ComboBox.ItemsSource = EnemyPlacer.GetEnemies().ToList();
            Enemy_ComboBox.SelectedIndex = LastEnemy;
            Count_ComboBox.ItemsSource = Enumerable.Range(1, 8).ToList();
            Count_ComboBox.SelectedIndex = LastCount;
            Factory_RadioButton.IsChecked = LastWasFactory;
            Direct_RadioButton.IsChecked = !LastWasFactory;
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            if (UseFactory && Trigger == EnemyPlacer.SpawnTrigger.RemoteEvent && RemoteEvent.Length == 0)
            {
                MessageBox.Show(this, "Type the name of the remote event that should spawn them.", Title);
                return;
            }
            LastEnemy = Enemy_ComboBox.SelectedIndex;
            LastCount = Count_ComboBox.SelectedIndex;
            LastWasFactory = UseFactory;
            DialogResult = true;
        }
    }
}
