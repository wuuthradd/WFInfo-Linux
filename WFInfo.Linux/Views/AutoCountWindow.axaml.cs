using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Newtonsoft.Json.Linq;

namespace WFInfo.Linux.Views
{
    public partial class AutoCountWindow : Window
    {
        private ObservableCollection<AutoCountItem> _items = new();

        public AutoCountWindow()
        {
            InitializeComponent();
            RewardList.ItemsSource = _items;
        }

        public void AddRewards(List<List<string>> rewards, short selectedIdx)
        {
            foreach (var screen in rewards)
            {
                var options = screen.FindAll(part => !string.IsNullOrEmpty(part));
                if (options.Count == 0) continue;
                string selectedPart = selectedIdx >= 0 && selectedIdx < screen.Count ? screen[selectedIdx] : null;
                _items.Add(new AutoCountItem(options, selectedPart));
            }
        }

        private void OnPointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                var pos = e.GetPosition((Avalonia.Visual)sender);
                if (pos.Y > 22) return;
                try { BeginMoveDrag(e); }
                catch (InvalidOperationException) { }
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Hide();

        private void ResizeGrip_PointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                try { BeginResizeDrag(WindowEdge.South, e); } catch (InvalidOperationException) { }
            }
        }

        private void AddItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is AutoCountItem item)
                SaveItems([item]);
        }

        private void DismissItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is AutoCountItem item)
            {
                _items.Remove(item);
            }
        }

        private void AddAll_Click(object sender, RoutedEventArgs e) => SaveItems(_items);

        private void DismissAll_Click(object sender, RoutedEventArgs e)
        {
            _items.Clear();
        }

        private void SaveItems(IEnumerable<AutoCountItem> items)
        {
            var pending = new List<(AutoCountItem Item, JObject Part, JToken Previous)>();
            bool unmatched = false;
            foreach (var item in items)
            {
                if (string.IsNullOrEmpty(item.SelectedPart)) continue;
                try
                {
                    var part = FindPart(item.SelectedPart);
                    if (part == null)
                    {
                        AppMain.AddLog($"AutoCount: part not found: {item.SelectedPart}");
                        unmatched = true;
                        continue;
                    }
                    var previous = part["owned"];
                    int owned = previous?.ToObject<int>() ?? 0;
                    part["owned"] = checked(owned + 1);
                    pending.Add((item, part, previous));
                }
                catch (Exception ex)
                {
                    AppMain.AddLog($"AutoCount: failed for {item.SelectedPart}: {ex.Message}");
                    unmatched = true;
                }
            }

            if (unmatched) AppMain.StatusUpdate("Some items could not be counted. Check the remaining rows.", 2);
            if (pending.Count == 0) return;
            try
            {
                // Commit only the file we changed, once per click.
                AppMain.dataBase.SaveEquipmentData();
            }
            catch (Exception ex)
            {
                // A part may occur more than once. Unwind in reverse so retry counts it once per row.
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var entry = pending[i];
                    if (entry.Previous == null) entry.Part.Remove("owned");
                    else entry.Part["owned"] = entry.Previous;
                }
                AppMain.AddLog($"AutoCount: failed to save: {ex.Message}");
                AppMain.StatusUpdate("Failed to save item count, check logs", 2);
                AppMain.SpawnErrorPopup(DateTime.UtcNow);
                return;
            }
            foreach (var entry in pending)
                _items.Remove(entry.Item);
            EquipmentWindow.ReloadIfOpen();
        }

        private static JObject FindPart(string partName)
        {
            if (!partName.Contains("Prime")) return null;
            string[] parts = partName.Split(new[] { "Prime" }, 2, StringSplitOptions.None);
            string primeName = parts[0] + "Prime";
            string partKey = primeName + (parts[1].Length > 10 && !parts[1].Contains("Kubrow")
                ? parts[1].Replace(" Blueprint", "") : parts[1]);
            return AppMain.dataBase.equipmentData[primeName]?["parts"]?[partKey] as JObject;
        }
    }

    public class AutoCountItem : System.ComponentModel.INotifyPropertyChanged
    {
        public List<string> Options { get; }
        private string _selectedPart;
        public string SelectedPart
        {
            get => _selectedPart;
            set
            {
                if (_selectedPart == value) return;
                _selectedPart = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SelectedPart)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        public AutoCountItem(List<string> options, string selectedPart)
        {
            Options = new List<string>(options);
            _selectedPart = selectedPart;
        }
    }
}