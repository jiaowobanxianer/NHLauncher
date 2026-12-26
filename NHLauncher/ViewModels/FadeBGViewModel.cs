using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using NHLauncher.Other;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace NHLauncher.ViewModels
{
    public partial class FadeBGViewModel : ViewModelBase
    {
        private static readonly Uri[] Frames = Enumerable.Range(0, 240)
            .Select(i => new Uri($"avares://NHLauncher/Assets/LoginBG/合成 1_{i:D5}.png"))
            .ToArray();

        private int _nextIndex;
        private int _generation;
        private bool _loading;
        private Bitmap? _previous;

        [ObservableProperty]
        private Bitmap? imageFromBinding;

        internal async Task AdvanceAsync()
        {
            if (_loading) return;
            _loading = true;
            var generation = _generation;
            try
            {
                var uri = Frames[_nextIndex];
                var bitmap = await Task.Run(() => ImageHelper.LoadFromResource(uri));
                if (generation != _generation)
                {
                    // 解码期间窗口已隐藏或关闭。
                    bitmap.Dispose();
                    return;
                }

                // 为上一帧保留一个绘制周期，不为每张图创建延时释放任务。
                _previous?.Dispose();
                _previous = ImageFromBinding;
                ImageFromBinding = bitmap;
                _nextIndex = (_nextIndex + 1) % Frames.Length;
            }
            finally
            {
                _loading = false;
            }
        }

        internal void ReleaseFrames()
        {
            _generation++;
            var current = ImageFromBinding;
            ImageFromBinding = null;
            current?.Dispose();
            _previous?.Dispose();
            _previous = null;
        }
    }
}
