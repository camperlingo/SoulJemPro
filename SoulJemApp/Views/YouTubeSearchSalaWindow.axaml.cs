using Avalonia.Controls;
using SoulJemApp.Models;
using System.Collections.Generic;

namespace SoulJemApp.Views
{
    public partial class YouTubeSearchSalaWindow : Window
    {
        public YouTubeSearchSalaWindow()
        {
            InitializeComponent();
        }

        public void UpdateResults(string query, List<YouTubeResultItem> results)
        {
            var titleText = this.FindControl<TextBlock>("TitleText");
            if (titleText != null)
            {
                titleText.Text = results.Count == 0
                    ? $"🔍 NESSUN RISULTATO PER: '{query.ToUpper()}'"
                    : $"🔍 RISULTATI PER: '{query.ToUpper()}'";
            }

            var listBox = this.FindControl<ListBox>("ResultsList");
            if (listBox != null)
            {
                listBox.ItemsSource = null;
                listBox.ItemsSource = results;
            }
        }

        public void ClearResults()
        {
            var listBox = this.FindControl<ListBox>("ResultsList");
            if (listBox != null)
                listBox.ItemsSource = null;
        }
    }
}
