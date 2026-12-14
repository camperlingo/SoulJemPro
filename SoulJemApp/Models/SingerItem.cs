using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;

namespace SoulJemApp.Models
{
    public class SingerItem : INotifyPropertyChanged
    {
        private string _name = "";
        public string Name
        {
            get => _name;
            set
            {
                if (_name != value)
                {
                    _name = value;
                    OnPropertyChanged();
                }
            }
        }

        private string _songTitle = "";
        public string SongTitle
        {
            get => _songTitle;
            set
            {
                if (_songTitle != value)
                {
                    _songTitle = value;
                    OnPropertyChanged();
                }
            }
        }

        private string _songPath = "";
        public string SongPath
        {
            get => _songPath;
            set
            {
                if (_songPath != value)
                {
                    _songPath = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _pitch = 0;
        public int Pitch
        {
            get => _pitch;
            set
            {
                if (_pitch != value)
                {
                    _pitch = value;
                    OnPropertyChanged();
                }
            }
        }

        private string _status = "IN ATTESA";
        public string Status
        {
            get => _status;
            set
            {
                if (_status != value)
                {
                    _status = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _progressValue = 0;
        public int ProgressValue
        {
            get => _progressValue;
            set
            {
                if (_progressValue != value)
                {
                    _progressValue = value;
                    OnPropertyChanged();
                }
            }
        }

        private IBrush _progressColor = Brushes.Transparent;
        public IBrush ProgressColor
        {
            get => _progressColor;
            set
            {
                if (!ReferenceEquals(_progressColor, value))
                {
                    _progressColor = value;
                    OnPropertyChanged();
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
