using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace OctoPlayer.Services
{
    /// <summary>
    /// Windows 탐색기와 같은 방식(셸 IShellItemImageFactory)으로 동영상 파일의
    /// 미리보기 이미지를 백그라운드에서 추출해 캐시합니다.
    /// 반환하는 BitmapSource는 Freeze되어 어떤 스레드에서도 사용할 수 있습니다.
    /// 추출 실패(미지원 코덱 등)한 파일은 null로 캐시되어 다시 시도하지 않습니다.
    /// </summary>
    public sealed class ThumbnailCache : IDisposable
    {
        private const int Capacity = 192;
        private readonly Dictionary<string, BitmapSource?> _cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _cachedPaths = new();
        private readonly Queue<string> _pending = new();
        private readonly object _gate = new();
        private readonly int _width;
        private readonly int _height;
        private readonly Action<string, BitmapSource> _onThumbnailReady;
        private bool _working;
        private bool _disposed;
        private string? _inFlight;

        public ThumbnailCache(int width, int height, Action<string, BitmapSource> onThumbnailReady)
        {
            _width = width;
            _height = height;
            _onThumbnailReady = onThumbnailReady;
        }

        public BitmapSource? TryGetCached(string path)
        {
            lock (_gate) return _cache.GetValueOrDefault(path);
        }

        // 스크롤하는 동안 지나친 행은 대기열에서 제거합니다. 추출 중인 한 장만 완료합니다.
        public void SetRequests(IEnumerable<string> paths)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _pending.Clear();
                foreach (string path in paths)
                {
                    if (!_cache.ContainsKey(path) && !StringComparer.OrdinalIgnoreCase.Equals(path, _inFlight))
                        _pending.Enqueue(path);
                }

                if (_working || _pending.Count == 0) return;
                _working = true;
                new Thread(ProcessQueue)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                    Name = "OctoPlayer.Thumbnails"
                }.Start();
            }
        }

        private void ProcessQueue()
        {
            while (true)
            {
                string path;
                lock (_gate)
                {
                    if (_disposed || _pending.Count == 0)
                    {
                        _working = false;
                        return;
                    }
                    _inFlight = path = _pending.Dequeue();
                }

                BitmapSource? bmp = null;
                try { bmp = ExtractShellThumbnail(path, _width, _height); }
                catch { /* 추출 실패도 캐시하여 같은 요청의 반복을 막습니다. */ }

                lock (_gate)
                {
                    _inFlight = null;
                    if (_disposed) return;
                    if (_cache.Count == Capacity) _cache.Remove(_cachedPaths.Dequeue());
                    _cache[path] = bmp;
                    _cachedPaths.Enqueue(path);
                }

                if (bmp != null) _onThumbnailReady(path, bmp);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _pending.Clear();
                _cachedPaths.Clear();
                _cache.Clear();
            }
        }

        // -------------------------------------------------------------------
        // Windows 셸 썸네일 추출 (탐색기가 보여주는 것과 동일한 이미지)
        // -------------------------------------------------------------------

        private static BitmapSource? ExtractShellThumbnail(string path, int width, int height)
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out IShellItemImageFactory factory);
            try
            {
                factory.GetImage(new NativeSize(width, height), SIIGBF_RESIZETOFIT, out IntPtr hBitmap);
                try
                {
                    BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze(); // 백그라운드 스레드에서 만들어도 UI 스레드에서 쓸 수 있게 고정
                    return source;
                }
                finally
                {
                    DeleteObject(hBitmap);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }

        private const int SIIGBF_RESIZETOFIT = 0x00;

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct NativeSize
        {
            public readonly int Width;
            public readonly int Height;

            public NativeSize(int width, int height)
            {
                Width = width;
                Height = height;
            }
        }

        [ComImport]
        [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            void GetImage(NativeSize size, int flags, out IntPtr phbm);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(
            string pszPath, IntPtr pbc, ref Guid riid, out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);
    }
}
