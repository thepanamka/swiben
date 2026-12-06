using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

using Application = System.Windows.Application;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBox = System.Windows.MessageBox;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using WpfColor = System.Windows.Media.Color;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfImage = System.Windows.Controls.Image;
using WpfContextMenu = System.Windows.Controls.ContextMenu;

namespace VinylNowPlaying
{
    // ==========================================
    // 1. DATA MODELS
    // ==========================================
    public class TrackInfo
    {
        public string Title { get; set; }
        public string Artist { get; set; }
        public string Album { get; set; }
        public string SourceApp { get; set; }
        public bool IsPlaying { get; set; }
        public TimeSpan Position { get; set; }
        public TimeSpan Duration { get; set; }
        public byte[] ThumbnailBytes { get; set; }

        public string TrackKey
        {
            get { return (Title ?? "") + "___" + (Artist ?? ""); }
        }
    }

    public class LyricLine
    {
        public TimeSpan Time { get; set; }
        public string Text { get; set; }
    }

    public class LyricsData
    {
        public List<LyricLine> Lines { get; set; }
        public bool IsSynced { get; set; }
        public string Source { get; set; }
    }

    // ==========================================
    // 2. LYRICS MANAGER (LRCLIB + LYRICS.OVH)
    // ==========================================
    public class LyricsManager
    {
        private readonly Dictionary<string, LyricsData> _cache = new Dictionary<string, LyricsData>();
        private readonly object _cacheLock = new object();

        static LyricsManager()
        {
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            }
            catch { }
        }

        public async Task<LyricsData> FetchLyricsAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(title) || title == "Неизвестный трек")
                return null;

            string key = (title ?? "").Trim().ToLowerInvariant() + "___" + (artist ?? "").Trim().ToLowerInvariant();
            lock (_cacheLock)
            {
                LyricsData cached;
                if (_cache.TryGetValue(key, out cached))
                    return cached;
            }

            string cleanTitle = CleanTrackTitle(title);
            string cleanArtist = CleanArtistName(artist);

            LyricsData result = null;

            try
            {
                // 1. LRCLIB exact get
                if (!string.IsNullOrWhiteSpace(cleanArtist) && cleanArtist != "Неизвестный исполнитель")
                {
                    string url = "https://lrclib.net/api/get?artist_name=" + Uri.EscapeDataString(cleanArtist)
                               + "&track_name=" + Uri.EscapeDataString(cleanTitle);
                    if (duration.TotalSeconds > 10)
                        url += "&duration=" + ((int)Math.Round(duration.TotalSeconds)).ToString();

                    string json = await HttpGetAsync(url, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(json))
                    {
                        result = ParseLrcLibSingle(json, duration);
                    }
                }

                if (ct.IsCancellationRequested) return null;

                // 2. LRCLIB search fallback
                if (result == null || result.Lines.Count == 0)
                {
                    string query = (cleanArtist == "Неизвестный исполнитель" ? "" : cleanArtist + " ") + cleanTitle;
                    string searchUrl = "https://lrclib.net/api/search?q=" + Uri.EscapeDataString(query.Trim());
                    string searchJson = await HttpGetAsync(searchUrl, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(searchJson))
                    {
                        result = ParseLrcLibSearch(searchJson, duration);
                    }
                }

                if (ct.IsCancellationRequested) return null;

                // 3. Lyrics.ovh plain lyrics fallback
                if ((result == null || result.Lines.Count == 0) && !string.IsNullOrWhiteSpace(cleanArtist) && cleanArtist != "Неизвестный исполнитель")
                {
                    string ovhUrl = "https://api.lyrics.ovh/v1/" + Uri.EscapeDataString(cleanArtist) + "/" + Uri.EscapeDataString(cleanTitle);
                    string ovhJson = await HttpGetAsync(ovhUrl, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(ovhJson))
                    {
                        result = ParseLyricsOvh(ovhJson, duration);
                    }
                }
            }
            catch { }

            if (result != null && result.Lines.Count > 0)
            {
                lock (_cacheLock)
                {
                    _cache[key] = result;
                }
            }

            return result;
        }

        private async Task<string> HttpGetAsync(string url, CancellationToken ct)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 5000;
                req.ReadWriteTimeout = 5000;
                req.UserAgent = "SwibenVinylWidget/1.0 (https://github.com/thepanamka/swiben)";
                req.Accept = "application/json";

                using (ct.Register(() => { try { req.Abort(); } catch { } }))
                using (HttpWebResponse resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                using (Stream stream = resp.GetResponseStream())
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return await reader.ReadToEndAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                return null;
            }
        }

        private LyricsData ParseLrcLibSingle(string json, TimeSpan duration)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> dict = ser.DeserializeObject(json) as Dictionary<string, object>;
                if (dict == null) return null;

                string synced = dict.ContainsKey("syncedLyrics") ? dict["syncedLyrics"] as string : null;
                string plain = dict.ContainsKey("plainLyrics") ? dict["plainLyrics"] as string : null;

                if (!string.IsNullOrWhiteSpace(synced))
                {
                    List<LyricLine> lines = ParseLrcText(synced);
                    if (lines.Count > 0)
                        return new LyricsData { Lines = lines, IsSynced = true, Source = "LRCLIB" };
                }

                if (!string.IsNullOrWhiteSpace(plain))
                {
                    List<LyricLine> lines = DistributePlainLyrics(plain, duration);
                    if (lines.Count > 0)
                        return new LyricsData { Lines = lines, IsSynced = false, Source = "LRCLIB" };
                }
            }
            catch { }
            return null;
        }

        private LyricsData ParseLrcLibSearch(string json, TimeSpan duration)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                object[] items = ser.DeserializeObject(json) as object[];
                if (items == null || items.Length == 0) return null;

                // Prefer first item with syncedLyrics
                Dictionary<string, object> plainFallback = null;
                foreach (object item in items)
                {
                    Dictionary<string, object> dict = item as Dictionary<string, object>;
                    if (dict == null) continue;

                    string synced = dict.ContainsKey("syncedLyrics") ? dict["syncedLyrics"] as string : null;
                    if (!string.IsNullOrWhiteSpace(synced))
                    {
                        List<LyricLine> lines = ParseLrcText(synced);
                        if (lines.Count > 0)
                            return new LyricsData { Lines = lines, IsSynced = true, Source = "LRCLIB" };
                    }

                    if (plainFallback == null && dict.ContainsKey("plainLyrics") && !string.IsNullOrWhiteSpace(dict["plainLyrics"] as string))
                    {
                        plainFallback = dict;
                    }
                }

                if (plainFallback != null)
                {
                    List<LyricLine> lines = DistributePlainLyrics(plainFallback["plainLyrics"] as string, duration);
                    if (lines.Count > 0)
                        return new LyricsData { Lines = lines, IsSynced = false, Source = "LRCLIB" };
                }
            }
            catch { }
            return null;
        }

        private LyricsData ParseLyricsOvh(string json, TimeSpan duration)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> dict = ser.DeserializeObject(json) as Dictionary<string, object>;
                if (dict == null) return null;
                string plain = dict.ContainsKey("lyrics") ? dict["lyrics"] as string : null;
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    List<LyricLine> lines = DistributePlainLyrics(plain, duration);
                    if (lines.Count > 0)
                        return new LyricsData { Lines = lines, IsSynced = false, Source = "Lyrics.ovh" };
                }
            }
            catch { }
            return null;
        }

        public static List<LyricLine> ParseLrcText(string lrc)
        {
            List<LyricLine> result = new List<LyricLine>();
            if (string.IsNullOrWhiteSpace(lrc)) return result;

            Regex timeRegex = new Regex(@"\[(\d{1,3}):(\d{2})(?:[\.:](\d{1,3}))?\]");
            string[] rawLines = lrc.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

            foreach (string rawLine in rawLines)
            {
                MatchCollection matches = timeRegex.Matches(rawLine);
                if (matches.Count == 0) continue;

                string text = timeRegex.Replace(rawLine, "").Trim();
                if (string.IsNullOrWhiteSpace(text))
                    text = "♪  ♪  ♪";

                foreach (Match m in matches)
                {
                    int mins = int.Parse(m.Groups[1].Value);
                    int secs = int.Parse(m.Groups[2].Value);
                    int ms = 0;
                    if (m.Groups[3].Success)
                    {
                        string frac = m.Groups[3].Value;
                        if (frac.Length == 1) ms = int.Parse(frac) * 100;
                        else if (frac.Length == 2) ms = int.Parse(frac) * 10;
                        else ms = int.Parse(frac.Substring(0, 3));
                    }
                    TimeSpan t = new TimeSpan(0, 0, mins, secs, ms);
                    result.Add(new LyricLine { Time = t, Text = text });
                }
            }

            result.Sort((a, b) => a.Time.CompareTo(b.Time));
            return result;
        }

        private List<LyricLine> DistributePlainLyrics(string plain, TimeSpan duration)
        {
            List<LyricLine> result = new List<LyricLine>();
            string[] raw = plain.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            List<string> nonEmpty = new List<string>();
            foreach (string s in raw)
            {
                string trimmed = s.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    nonEmpty.Add(trimmed);
            }
            if (nonEmpty.Count == 0) return result;

            double totalSec = duration.TotalSeconds > 15 ? duration.TotalSeconds - 5 : nonEmpty.Count * 3.2;
            double step = totalSec / nonEmpty.Count;
            for (int i = 0; i < nonEmpty.Count; i++)
            {
                result.Add(new LyricLine
                {
                    Time = TimeSpan.FromSeconds(2.0 + i * step),
                    Text = nonEmpty[i]
                });
            }
            return result;
        }

        private string CleanTrackTitle(string title)
        {
            if (string.IsNullOrEmpty(title)) return "";
            string s = Regex.Replace(title, @"\s*[\(\[]\s*(feat\.?|ft\.?|official\s*(video|audio|music\s*video)|lyrics?|prod\.?.*?|slowed.*?|reverb.*?)\s*[\)\]]", "", RegexOptions.IgnoreCase);
            return s.Trim();
        }

        private string CleanArtistName(string artist)
        {
            if (string.IsNullOrEmpty(artist)) return "";
            // Take primary artist if comma-separated (e.g. "Aarne, Toxi$, OG Buda" -> "Aarne")
            int comma = artist.IndexOf(',');
            if (comma > 0)
                return artist.Substring(0, comma).Trim();
            return artist.Trim();
        }
    }

    // ==========================================
    // 3. WINDOWS MEDIA SESSION MANAGER (GSMTC)
    // ==========================================
    public class MediaManager
    {
        private object _sessionManager;
        private Type _mgrType;
        private Assembly _rtAsm;
        private MethodInfo _asTaskGeneric;

        private Type _propType;
        private Type _streamType;

        private object _currentSession;
        private string _lastTrackKey = "";
        private bool _lastIsPlaying = false;

        public event Action<TrackInfo> TrackChanged;
        public event Action<bool> PlaybackStateChanged;
        public event Action<TimeSpan, TimeSpan> TimelineUpdated;

        public bool IsInitialized { get; private set; }

        public async Task InitializeAsync()
        {
            try
            {
                _mgrType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media, ContentType=WindowsRuntime");
                if (_mgrType == null) return;

                _propType = Type.GetType("Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties, Windows.Media, ContentType=WindowsRuntime");
                _streamType = Type.GetType("Windows.Storage.Streams.IRandomAccessStreamWithContentType, Windows.Storage, ContentType=WindowsRuntime")
                           ?? Type.GetType("Windows.Storage.Streams.IRandomAccessStream, Windows.Storage, ContentType=WindowsRuntime");

                _rtAsm = Assembly.Load("System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
                Type extType = _rtAsm.GetType("System.WindowsRuntimeSystemExtensions");

                foreach (var m in extType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "AsTask" && m.IsGenericMethod && m.GetParameters().Length == 1)
                    {
                        _asTaskGeneric = m;
                        break;
                    }
                }

                MethodInfo reqMethod = _mgrType.GetMethod("RequestAsync", BindingFlags.Public | BindingFlags.Static);
                object asyncOp = reqMethod.Invoke(null, null);

                MethodInfo asTask = _asTaskGeneric.MakeGenericMethod(_mgrType);
                Task mgrTask = (Task)asTask.Invoke(null, new object[] { asyncOp });
                await mgrTask.ConfigureAwait(false);

                _sessionManager = mgrTask.GetType().GetProperty("Result").GetValue(mgrTask, null);
                IsInitialized = (_sessionManager != null);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("MediaManager Init Error: " + ex.Message);
            }
        }

        public async Task UpdateAsync()
        {
            if (!IsInitialized || _sessionManager == null) return;

            try
            {
                object session = null;
                try
                {
                    MethodInfo getCurSession = _mgrType.GetMethod("GetCurrentSession", BindingFlags.Public | BindingFlags.Instance);
                    session = getCurSession.Invoke(_sessionManager, null);
                }
                catch { }

                try
                {
                    MethodInfo getAllSessions = _mgrType.GetMethod("GetSessions", BindingFlags.Public | BindingFlags.Instance);
                    object allSessionsList = getAllSessions.Invoke(_sessionManager, null);
                    if (allSessionsList is IEnumerable)
                    {
                        object playingSession = null;
                        foreach (object s in (IEnumerable)allSessionsList)
                        {
                            if (s == null) continue;
                            int status = GetSessionPlaybackStatus(s);
                            if (status == 4) // Playing
                            {
                                playingSession = s;
                                break;
                            }
                        }
                        if (playingSession != null)
                        {
                            session = playingSession;
                        }
                        else if (session == null)
                        {
                            IEnumerator en = ((IEnumerable)allSessionsList).GetEnumerator();
                            if (en.MoveNext())
                                session = en.Current;
                        }
                    }
                }
                catch { }

                _currentSession = session;

                if (session == null)
                {
                    if (_lastIsPlaying)
                    {
                        _lastIsPlaying = false;
                        if (PlaybackStateChanged != null)
                            PlaybackStateChanged(false);
                    }
                    return;
                }

                Type sessionType = session.GetType();

                int statusInt = GetSessionPlaybackStatus(session);
                bool isPlaying = (statusInt == 4);

                if (isPlaying != _lastIsPlaying)
                {
                    _lastIsPlaying = isPlaying;
                    if (PlaybackStateChanged != null)
                        PlaybackStateChanged(isPlaying);
                }

                object propOp = sessionType.GetMethod("TryGetMediaPropertiesAsync").Invoke(session, null);
                if (propOp == null) return;

                MethodInfo asTaskProp = _asTaskGeneric.MakeGenericMethod(_propType);
                Task propTask = (Task)asTaskProp.Invoke(null, new object[] { propOp });
                await propTask.ConfigureAwait(false);

                object props = propTask.GetType().GetProperty("Result").GetValue(propTask, null);
                if (props != null)
                {
                    Type pt = props.GetType();
                    string title = pt.GetProperty("Title").GetValue(props, null) as string ?? "";
                    string artist = pt.GetProperty("Artist").GetValue(props, null) as string ?? "";
                    string album = pt.GetProperty("AlbumTitle").GetValue(props, null) as string ?? "";
                    string appId = sessionType.GetProperty("SourceAppUserModelId").GetValue(session, null) as string ?? "";

                    string friendlyApp = CleanAppId(appId);
                    string key = title + "___" + artist;

                    TimeSpan position = TimeSpan.Zero;
                    TimeSpan duration = TimeSpan.Zero;
                    try
                    {
                        MethodInfo getTimeline = sessionType.GetMethod("GetTimelineProperties");
                        object timeline = getTimeline.Invoke(session, null);
                        if (timeline != null)
                        {
                            Type tt = timeline.GetType();
                            position = (TimeSpan)tt.GetProperty("Position").GetValue(timeline, null);
                            duration = (TimeSpan)tt.GetProperty("EndTime").GetValue(timeline, null);

                            object lastUp = tt.GetProperty("LastUpdatedTime").GetValue(timeline, null);
                            if (lastUp is DateTimeOffset && isPlaying)
                            {
                                DateTimeOffset dto = (DateTimeOffset)lastUp;
                                TimeSpan delta = DateTimeOffset.Now - dto;
                                if (delta.TotalSeconds > 0 && delta.TotalHours < 24)
                                {
                                    position += delta;
                                    if (duration.TotalSeconds > 0 && position > duration)
                                        position = duration;
                                }
                            }
                        }
                    }
                    catch { }

                    if (TimelineUpdated != null)
                        TimelineUpdated(position, duration);

                    if (key != _lastTrackKey && (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(artist)))
                    {
                        _lastTrackKey = key;

                        byte[] thumbBytes = null;
                        try
                        {
                            object thumbRef = pt.GetProperty("Thumbnail").GetValue(props, null);
                            if (thumbRef != null)
                            {
                                thumbBytes = await ExtractThumbnailBytesAsync(thumbRef).ConfigureAwait(false);
                            }
                        }
                        catch { }

                        TrackInfo info = new TrackInfo
                        {
                            Title = string.IsNullOrEmpty(title) ? "Неизвестный трек" : title,
                            Artist = string.IsNullOrEmpty(artist) ? "Неизвестный исполнитель" : artist,
                            Album = album,
                            SourceApp = friendlyApp,
                            IsPlaying = isPlaying,
                            Position = position,
                            Duration = duration,
                            ThumbnailBytes = thumbBytes
                        };

                        if (TrackChanged != null)
                            TrackChanged(info);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("MediaManager Update Error: " + ex);
            }
        }

        private int GetSessionPlaybackStatus(object session)
        {
            if (session == null) return 0;
            try
            {
                MethodInfo getPlayback = session.GetType().GetMethod("GetPlaybackInfo");
                object pb = getPlayback.Invoke(session, null);
                if (pb != null)
                {
                    object statusObj = pb.GetType().GetProperty("PlaybackStatus").GetValue(pb, null);
                    return Convert.ToInt32(statusObj);
                }
            }
            catch { }
            return 0;
        }

        private async Task<byte[]> ExtractThumbnailBytesAsync(object thumbRef)
        {
            if (thumbRef == null || _streamType == null) return null;
            MethodInfo openMethod = thumbRef.GetType().GetMethod("OpenReadAsync");
            if (openMethod == null) return null;

            object asyncOp = openMethod.Invoke(thumbRef, null);
            MethodInfo asTask = _asTaskGeneric.MakeGenericMethod(_streamType);
            Task streamTask = (Task)asTask.Invoke(null, new object[] { asyncOp });
            await streamTask.ConfigureAwait(false);

            object rasStream = streamTask.GetType().GetProperty("Result").GetValue(streamTask, null);
            if (rasStream == null) return null;

            Type extType = _rtAsm.GetType("System.IO.WindowsRuntimeStreamExtensions");
            MethodInfo asStreamMethod = null;
            foreach (var m in extType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "AsStreamForRead" && m.GetParameters().Length == 1)
                {
                    asStreamMethod = m;
                    break;
                }
            }
            if (asStreamMethod == null) return null;

            using (Stream dotNetStream = (Stream)asStreamMethod.Invoke(null, new object[] { rasStream }))
            using (MemoryStream ms = new MemoryStream())
            {
                await dotNetStream.CopyToAsync(ms);
                return ms.ToArray();
            }
        }

        private string CleanAppId(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "Музыка";
            string lower = raw.ToLowerInvariant();
            if (lower.Contains("yandex") || lower.Contains("music")) return "Яндекс Музыка";
            if (lower.Contains("spotify")) return "Spotify";
            if (lower.Contains("chrome")) return "Chrome";
            if (lower.Contains("firefox")) return "Firefox";
            if (lower.Contains("msedge") || lower.Contains("edge")) return "Edge";
            if (lower.Contains("opera")) return "Opera";
            if (lower.Contains("telegram")) return "Telegram";
            if (lower.Contains("discord")) return "Discord";
            if (lower.Contains("vlc")) return "VLC";
            if (lower.Contains("aimp")) return "AIMP";
            if (lower.Contains("foobar")) return "Foobar2000";
            if (lower.Contains("apple")) return "Apple Music";
            if (lower.Contains("vk")) return "VK Музыка";

            int lastSlash = Math.Max(raw.LastIndexOf('\\'), raw.LastIndexOf('/'));
            if (lastSlash >= 0 && lastSlash < raw.Length - 1)
                raw = raw.Substring(lastSlash + 1);
            if (raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                raw = raw.Substring(0, raw.Length - 4);

            return raw;
        }
    }

    // ==========================================
    // 4. MAIN LIQUID GLASS OVERLAY WINDOW + KARAOKE
    // ==========================================
    public class MainWindow : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const double WindowWidth = 358.0;
        private const double PillSlotHeight = 96.0;
        private const double LyricsSlotHeight = 110.0;
        private const double WindowHeight = PillSlotHeight + LyricsSlotHeight; // 206

        private const double CapsuleLeft = 50.0;
        private const double CapsuleWidth = 290.0;
        private const double CapsuleHeight = 74.0;
        private const double CapsuleRadius = 37.0;

        private const double LyricsCardHeight = 104.0;
        private const double LyricsCardRadius = 24.0;

        private const double VinylLeft = 18.0;
        private const double VinylSize = 84.0;
        private const double ProgressMaxWidth = 214.0;

        private static readonly WpfColor DefaultAccentColor = WpfColor.FromRgb(108, 168, 255);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        private Grid _rootContainer;
        private RowDefinition _topLyricsRow;
        private RowDefinition _pillRow;
        private RowDefinition _bottomLyricsRow;
        private TranslateTransform _slideTransform;

        // Pill Elements
        private Border _capsuleCard;
        private Grid _vinylDisc;
        private RotateTransform _vinylRotation;
        private Storyboard _rotationStoryboard;
        private Ellipse _coverLabel;
        private ImageBrush _coverBrush;
        private TextBlock _txtTitle;
        private TextBlock _txtArtist;
        private TextBlock _txtTime;
        private Grid _barTrack;
        private Border _progressBarTrack;
        private Border _progressBarFill;
        private Ellipse _progressOrb;

        // Karaoke Liquid Glass Panel Elements
        private Border _lyricsCard;
        private TranslateTransform _lyricsSlideTransform;
        private StackPanel _lyricsLinesHost;
        private TranslateTransform _lyricsScrollTransform;
        private TextBlock _txtLyricPrev;
        private TextBlock _txtLyricCurr;
        private TextBlock _txtLyricNext;
        private bool _lyricsPanelShown = false;
        private bool _lyricsEnabled = true;
        private bool _isFlyingInPending = false;
        private Task _activeLyricsFetchTask = null;

        // Optical Brushes & Shimmer
        private GradientStop _ambientGlowStop0;
        private GradientStop _ambientGlowStop1;
        private GradientStop _lyricsGlowStop0;
        private GradientStop _lyricsGlowStop1;
        private GradientStop _progressFillEndStop;
        private DropShadowEffect _progressGlowEffect;
        private TranslateTransform _shimmerTransform;

        private VisualBrush _defaultCoverBrush;
        private BitmapImage _vinylBaseTexture;
        private ImageBrush _frostNoiseBrush;

        private bool _isFlownIn = false;
        private DispatcherTimer _pollTimer;
        private DispatcherTimer _smoothTimelineTimer;
        private DispatcherTimer _flyOutGraceTimer;
        private DispatcherTimer _lyricsHideGraceTimer;
        private MediaManager _media;
        private LyricsManager _lyricsManager = new LyricsManager();
        private CancellationTokenSource _lyricsCts;
        private LyricsData _currentLyrics;
        private int _lastActiveLyricIndex = -2;

        // Smooth live timeline tracking
        private TimeSpan _currentPosition = TimeSpan.Zero;
        private TimeSpan _duration = TimeSpan.Zero;
        private DateTime _lastUpdateMoment = DateTime.MinValue;
        private bool _isPlaying = false;

        public MainWindow(MediaManager media)
        {
            _media = media;

            InitializeWindowProperties();
            CreateDefaultAssets();
            BuildUI();

            _pollTimer = new DispatcherTimer();
            _pollTimer.Interval = TimeSpan.FromMilliseconds(400);
            _pollTimer.Tick += async (s, e) =>
            {
                await _media.UpdateAsync();
            };

            _smoothTimelineTimer = new DispatcherTimer();
            _smoothTimelineTimer.Interval = TimeSpan.FromMilliseconds(100);
            _smoothTimelineTimer.Tick += (s, e) =>
            {
                UpdateLiveTimeline();
            };

            _flyOutGraceTimer = new DispatcherTimer();
            _flyOutGraceTimer.Interval = TimeSpan.FromSeconds(2.0);
            _flyOutGraceTimer.Tick += (s, e) =>
            {
                _flyOutGraceTimer.Stop();
                if (!_isPlaying)
                {
                    FlyOut();
                }
            };

            _lyricsHideGraceTimer = new DispatcherTimer();
            _lyricsHideGraceTimer.Interval = TimeSpan.FromSeconds(2.0);
            _lyricsHideGraceTimer.Tick += (s, e) =>
            {
                _lyricsHideGraceTimer.Stop();
                if (_currentLyrics == null || _currentLyrics.Lines == null || _currentLyrics.Lines.Count == 0)
                {
                    HideKaraokeCard(false);
                }
            };

            Loaded += OnLoaded;
        }

        private void InitializeWindowProperties()
        {
            Title = "Vinyl Now Playing";
            Width = WindowWidth;
            Height = WindowHeight;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = WpfBrushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;

            Rect workArea = SystemParameters.WorkArea;
            Left = workArea.Right - Width - 18;
            Top = workArea.Bottom - Height - 18;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr handle = new WindowInteropHelper(this).Handle;
            int exStyle = GetWindowLong(handle, GWL_EXSTYLE);
            SetWindowLong(handle, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        }

        private void CreateDefaultAssets()
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                Stream stream = asm.GetManifestResourceStream("VinylWidget.vinyl_base.png");
                if (stream == null && File.Exists("assets\\vinyl_base.png"))
                {
                    stream = File.OpenRead("assets\\vinyl_base.png");
                }
                if (stream != null)
                {
                    using (stream)
                    {
                        _vinylBaseTexture = new BitmapImage();
                        _vinylBaseTexture.BeginInit();
                        _vinylBaseTexture.CacheOption = BitmapCacheOption.OnLoad;
                        _vinylBaseTexture.StreamSource = stream;
                        _vinylBaseTexture.EndInit();
                        _vinylBaseTexture.Freeze();
                    }
                }
            }
            catch { }

            _frostNoiseBrush = CreateFrostNoiseBrush();

            Grid defGrid = new Grid { Width = 48, Height = 48 };
            Ellipse bg = new Ellipse
            {
                Width = 48,
                Height = 48,
                Fill = new RadialGradientBrush(WpfColor.FromRgb(220, 52, 88), WpfColor.FromRgb(82, 16, 38))
            };
            Ellipse innerRing = new Ellipse
            {
                Width = 36,
                Height = 36,
                Stroke = new SolidColorBrush(WpfColor.FromArgb(65, 255, 220, 230)),
                StrokeThickness = 0.8
            };
            TextBlock note = new TextBlock
            {
                Text = "♫",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(WpfColor.FromArgb(220, 255, 240, 245)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 7)
            };
            defGrid.Children.Add(bg);
            defGrid.Children.Add(innerRing);
            defGrid.Children.Add(note);
            _defaultCoverBrush = new VisualBrush(defGrid) { Stretch = Stretch.UniformToFill };
        }

        private ImageBrush CreateFrostNoiseBrush()
        {
            const int size = 96;
            byte[] pixels = new byte[size * size * 4];
            Random rng = new Random(1337);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte v = (byte)rng.Next(185, 256);
                byte a = (byte)rng.Next(8, 26);
                pixels[i] = v;
                pixels[i + 1] = v;
                pixels[i + 2] = v;
                pixels[i + 3] = a;
            }

            WriteableBitmap wb = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
            wb.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);
            wb.Freeze();

            return new ImageBrush(wb)
            {
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, size, size),
                ViewportUnits = BrushMappingMode.Absolute,
                Opacity = 0.08
            };
        }

        private LinearGradientBrush CreateFresnelBorderBrush()
        {
            LinearGradientBrush b = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(220, 255, 255, 255), 0.00));
            b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(108, 212, 234, 255), 0.24));
            b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(32, 255, 255, 255), 0.50));
            b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(56, 160, 200, 255), 0.78));
            b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(155, 222, 240, 255), 1.00));
            return b;
        }

        private void BuildUI()
        {
            _slideTransform = new TranslateTransform(420, 0);

            _rootContainer = new Grid
            {
                Width = WindowWidth,
                Height = WindowHeight,
                Background = WpfBrushes.Transparent,
                RenderTransform = _slideTransform,
                ClipToBounds = false
            };

            _topLyricsRow = new RowDefinition { Height = new GridLength(LyricsSlotHeight) };
            _pillRow = new RowDefinition { Height = new GridLength(PillSlotHeight) };
            _bottomLyricsRow = new RowDefinition { Height = new GridLength(0) };
            _rootContainer.RowDefinitions.Add(_topLyricsRow);
            _rootContainer.RowDefinitions.Add(_pillRow);
            _rootContainer.RowDefinitions.Add(_bottomLyricsRow);

            _rootContainer.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2)
                {
                    ResetPosition();
                    return;
                }
                if (e.ButtonState == MouseButtonState.Pressed)
                {
                    DragMove();
                    UpdateKaraokePlacement();
                }
            };

            _rootContainer.ContextMenu = CreateContextMenu();

            // =========================================================
            // 0. KARAOKE LIQUID GLASS CARD (EMERGES ABOVE OR BELOW PILL)
            // =========================================================
            BuildKaraokeCard();
            System.Windows.Controls.Panel.SetZIndex(_lyricsCard, 1);
            Grid.SetRow(_lyricsCard, 0);
            _rootContainer.Children.Add(_lyricsCard);

            // =========================================================
            // 1. PILL SLOT CONTAINER
            // =========================================================
            Grid pillContainer = new Grid
            {
                Width = WindowWidth,
                Height = PillSlotHeight,
                Background = WpfBrushes.Transparent,
                ClipToBounds = false
            };
            System.Windows.Controls.Panel.SetZIndex(pillContainer, 2);
            Grid.SetRow(pillContainer, 1);

            _capsuleCard = new Border
            {
                Width = CapsuleWidth,
                Height = CapsuleHeight,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(CapsuleLeft, 0, 0, 0),
                CornerRadius = new CornerRadius(CapsuleRadius),
                BorderBrush = CreateFresnelBorderBrush(),
                BorderThickness = new Thickness(1.4),
                Effect = new DropShadowEffect
                {
                    Color = WpfColor.FromRgb(4, 6, 12),
                    BlurRadius = 22,
                    ShadowDepth = 6,
                    Direction = 315,
                    Opacity = 0.72
                }
            };

            Grid glassClipRoot = new Grid
            {
                Clip = new RectangleGeometry(new Rect(0, 0, CapsuleWidth - 2.8, CapsuleHeight - 2.8), CapsuleRadius - 1.4, CapsuleRadius - 1.4)
            };

            // Smoked Liquid Glass Base
            LinearGradientBrush smokedGlassBg = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0.95, 1)
            };
            smokedGlassBg.GradientStops.Add(new GradientStop(WpfColor.FromArgb(178, 22, 26, 36), 0.0));
            smokedGlassBg.GradientStops.Add(new GradientStop(WpfColor.FromArgb(196, 13, 15, 23), 0.55));
            smokedGlassBg.GradientStops.Add(new GradientStop(WpfColor.FromArgb(208, 9, 11, 17), 1.0));
            glassClipRoot.Children.Add(new Border { Background = smokedGlassBg, IsHitTestVisible = false });

            // Adaptive Album-Cover Chromatic Refraction
            _ambientGlowStop0 = new GradientStop(WpfColor.FromArgb(100, DefaultAccentColor.R, DefaultAccentColor.G, DefaultAccentColor.B), 0.0);
            _ambientGlowStop1 = new GradientStop(WpfColor.FromArgb(38, DefaultAccentColor.R, DefaultAccentColor.G, DefaultAccentColor.B), 0.45);
            RadialGradientBrush ambientRefraction = new RadialGradientBrush
            {
                Center = new Point(0.08, 0.55),
                GradientOrigin = new Point(0.05, 0.50),
                RadiusX = 0.78,
                RadiusY = 0.95
            };
            ambientRefraction.GradientStops.Add(_ambientGlowStop0);
            ambientRefraction.GradientStops.Add(_ambientGlowStop1);
            ambientRefraction.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 0, 0, 0), 1.0));
            glassClipRoot.Children.Add(new Border { Background = ambientRefraction, IsHitTestVisible = false });

            // Secondary cool ice-tint reflection
            RadialGradientBrush coolCaustic = new RadialGradientBrush
            {
                Center = new Point(0.88, 0.14),
                GradientOrigin = new Point(0.92, 0.08),
                RadiusX = 0.55,
                RadiusY = 0.65
            };
            coolCaustic.GradientStops.Add(new GradientStop(WpfColor.FromArgb(46, 185, 224, 255), 0.0));
            coolCaustic.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 185, 224, 255), 1.0));
            glassClipRoot.Children.Add(new Border { Background = coolCaustic, IsHitTestVisible = false });

            // Frosted micro-grain
            glassClipRoot.Children.Add(new Border { Background = _frostNoiseBrush, IsHitTestVisible = false });

            // Top glass meniscus
            LinearGradientBrush topMeniscusBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            topMeniscusBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(74, 255, 255, 255), 0.00));
            topMeniscusBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(24, 232, 245, 255), 0.44));
            topMeniscusBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 255, 255, 255), 1.00));
            glassClipRoot.Children.Add(new Border
            {
                Height = 35,
                VerticalAlignment = VerticalAlignment.Top,
                Background = topMeniscusBrush,
                IsHitTestVisible = false
            });

            // Bottom internal caustic bounce
            LinearGradientBrush bottomBounceBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            bottomBounceBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 200, 228, 255), 0.0));
            bottomBounceBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(28, 200, 228, 255), 1.0));
            glassClipRoot.Children.Add(new Border
            {
                Height = 16,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = bottomBounceBrush,
                IsHitTestVisible = false
            });

            // Animated liquid specular shimmer beam
            _shimmerTransform = new TranslateTransform(-140, 0);
            LinearGradientBrush shimmerBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0)
            };
            shimmerBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 255, 255, 255), 0.0));
            shimmerBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(54, 235, 248, 255), 0.5));
            shimmerBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 255, 255, 255), 1.0));
            glassClipRoot.Children.Add(new Border
            {
                Width = 96,
                Height = 120,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = shimmerBrush,
                IsHitTestVisible = false,
                RenderTransform = new TransformGroup
                {
                    Children = new TransformCollection
                    {
                        new SkewTransform(-22, 0),
                        _shimmerTransform
                    }
                }
            });

            // Inner 3D glass bevel
            LinearGradientBrush innerBevelBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            innerBevelBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(92, 255, 255, 255), 0.0));
            innerBevelBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(14, 255, 255, 255), 0.45));
            innerBevelBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(40, 195, 224, 255), 1.0));
            glassClipRoot.Children.Add(new Border
            {
                Margin = new Thickness(0.5),
                CornerRadius = new CornerRadius(CapsuleRadius - 2),
                BorderBrush = innerBevelBrush,
                BorderThickness = new Thickness(1.0),
                IsHitTestVisible = false
            });

            // Metadata (Title, Artist, Liquid Progress Timeline)
            Grid metaGrid = new Grid
            {
                Margin = new Thickness(58, 9, 18, 8)
            };
            metaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            metaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            metaGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            metaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            DropShadowEffect textReadabilityShadow = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 6,
                ShadowDepth = 1,
                Direction = 270,
                Opacity = 0.72
            };

            _txtTitle = new TextBlock
            {
                Text = "Ожидание трека...",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(WpfColor.FromRgb(252, 253, 255)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = ProgressMaxWidth,
                Effect = textReadabilityShadow
            };
            Grid.SetRow(_txtTitle, 0);
            metaGrid.Children.Add(_txtTitle);

            _txtArtist = new TextBlock
            {
                Text = "Запустите музыку",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(WpfColor.FromArgb(215, 218, 228, 244)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0),
                MaxWidth = ProgressMaxWidth,
                Effect = textReadabilityShadow
            };
            Grid.SetRow(_txtArtist, 1);
            metaGrid.Children.Add(_txtArtist);

            Grid progContainer = new Grid
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 1)
            };
            progContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            progContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _barTrack = new Grid { Height = 8 };
            _progressBarTrack = new Border
            {
                Height = 4.0,
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(WpfColor.FromArgb(48, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(WpfColor.FromArgb(38, 255, 255, 255)),
                BorderThickness = new Thickness(0.6),
                CornerRadius = new CornerRadius(2.0)
            };
            _barTrack.Children.Add(_progressBarTrack);

            _progressFillEndStop = new GradientStop(WpfColor.FromRgb(215, 236, 255), 1.0);
            LinearGradientBrush liquidProgressBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0)
            };
            liquidProgressBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(240, 255, 255, 255), 0.0));
            liquidProgressBrush.GradientStops.Add(_progressFillEndStop);

            _progressGlowEffect = new DropShadowEffect
            {
                Color = DefaultAccentColor,
                BlurRadius = 8,
                ShadowDepth = 0,
                Opacity = 0.85
            };

            _progressBarFill = new Border
            {
                Height = 4.0,
                Width = 0,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = liquidProgressBrush,
                CornerRadius = new CornerRadius(2.0),
                Effect = _progressGlowEffect
            };
            _barTrack.Children.Add(_progressBarFill);

            _progressOrb = new Ellipse
            {
                Width = 6.5,
                Height = 6.5,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = WpfBrushes.White,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(-3.25, 0, 0, 0),
                Effect = new DropShadowEffect
                {
                    Color = Colors.White,
                    BlurRadius = 6,
                    ShadowDepth = 0,
                    Opacity = 0.92
                }
            };
            _barTrack.Children.Add(_progressOrb);

            Grid.SetRow(_barTrack, 0);
            progContainer.Children.Add(_barTrack);

            _txtTime = new TextBlock
            {
                Text = "00:00 / 00:00",
                FontSize = 9.5,
                Foreground = new SolidColorBrush(WpfColor.FromArgb(195, 205, 218, 238)),
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 1, 0, 0),
                Effect = textReadabilityShadow
            };
            Grid.SetRow(_txtTime, 1);
            progContainer.Children.Add(_txtTime);

            Grid.SetRow(progContainer, 3);
            metaGrid.Children.Add(progContainer);

            glassClipRoot.Children.Add(metaGrid);
            _capsuleCard.Child = glassClipRoot;
            pillContainer.Children.Add(_capsuleCard);

            // =========================================================
            // 2. SPINNING VINYL RECORD + STATIONARY GLASS DOME LENS
            // =========================================================
            Grid vinylWrapper = new Grid
            {
                Width = VinylSize,
                Height = VinylSize,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(VinylLeft, 0, 0, 0),
                Effect = new DropShadowEffect
                {
                    Color = WpfColor.FromRgb(4, 6, 12),
                    BlurRadius = 16,
                    ShadowDepth = 4,
                    Direction = 315,
                    Opacity = 0.85
                }
            };

            _vinylDisc = new Grid
            {
                Width = VinylSize,
                Height = VinylSize,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            _vinylRotation = new RotateTransform(0);
            _vinylDisc.RenderTransform = _vinylRotation;

            if (_vinylBaseTexture != null)
            {
                _vinylDisc.Children.Add(new WpfImage
                {
                    Source = _vinylBaseTexture,
                    Width = VinylSize,
                    Height = VinylSize,
                    Stretch = Stretch.UniformToFill
                });
            }
            else
            {
                _vinylDisc.Children.Add(new Ellipse
                {
                    Width = VinylSize,
                    Height = VinylSize,
                    Fill = new RadialGradientBrush(WpfColor.FromRgb(30, 32, 38), WpfColor.FromRgb(10, 12, 16)),
                    Stroke = new SolidColorBrush(WpfColor.FromRgb(65, 70, 82)),
                    StrokeThickness = 1.2
                });
            }

            _coverBrush = new ImageBrush { Stretch = Stretch.UniformToFill };
            _coverLabel = new Ellipse
            {
                Width = 38,
                Height = 38,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = _defaultCoverBrush
            };
            _vinylDisc.Children.Add(_coverLabel);

            vinylWrapper.Children.Add(_vinylDisc);

            Grid glassLensOverlay = new Grid
            {
                Width = VinylSize,
                Height = VinylSize,
                IsHitTestVisible = false
            };

            LinearGradientBrush discRimBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            discRimBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(150, 255, 255, 255), 0.0));
            discRimBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(24, 255, 255, 255), 0.5));
            discRimBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(90, 195, 224, 255), 1.0));

            glassLensOverlay.Children.Add(new Ellipse
            {
                Width = VinylSize,
                Height = VinylSize,
                Stroke = discRimBrush,
                StrokeThickness = 1.3
            });

            LinearGradientBrush domeSheen = new LinearGradientBrush
            {
                StartPoint = new Point(0.15, 0),
                EndPoint = new Point(0.75, 0.85)
            };
            domeSheen.GradientStops.Add(new GradientStop(WpfColor.FromArgb(52, 255, 255, 255), 0.0));
            domeSheen.GradientStops.Add(new GradientStop(WpfColor.FromArgb(14, 225, 242, 255), 0.35));
            domeSheen.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 255, 255, 255), 0.62));

            glassLensOverlay.Children.Add(new Ellipse
            {
                Width = 82,
                Height = 82,
                Fill = domeSheen
            });

            glassLensOverlay.Children.Add(new Ellipse
            {
                Width = 39,
                Height = 39,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Stroke = discRimBrush,
                StrokeThickness = 1.4
            });

            glassLensOverlay.Children.Add(new Ellipse
            {
                Width = 9,
                Height = 9,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(WpfColor.FromArgb(240, 12, 14, 18)),
                Stroke = new SolidColorBrush(WpfColor.FromArgb(170, 220, 235, 255)),
                StrokeThickness = 1.1
            });

            vinylWrapper.Children.Add(glassLensOverlay);
            pillContainer.Children.Add(vinylWrapper);
            _rootContainer.Children.Add(pillContainer);

            Content = _rootContainer;

            SetupVinylAnimation();
        }

        private void BuildKaraokeCard()
        {
            _lyricsSlideTransform = new TranslateTransform(0, 22);

            _lyricsCard = new Border
            {
                Width = CapsuleWidth,
                Height = LyricsCardHeight,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(CapsuleLeft, 0, 0, 6),
                CornerRadius = new CornerRadius(LyricsCardRadius),
                BorderBrush = CreateFresnelBorderBrush(),
                BorderThickness = new Thickness(1.3),
                Opacity = 0,
                Visibility = Visibility.Collapsed,
                RenderTransform = _lyricsSlideTransform,
                Effect = new DropShadowEffect
                {
                    Color = WpfColor.FromRgb(4, 6, 12),
                    BlurRadius = 20,
                    ShadowDepth = 5,
                    Direction = 315,
                    Opacity = 0.7
                }
            };

            Grid clipRoot = new Grid
            {
                Clip = new RectangleGeometry(new Rect(0, 0, CapsuleWidth - 2.6, LyricsCardHeight - 2.6), LyricsCardRadius - 1.3, LyricsCardRadius - 1.3)
            };

            // Smoked Liquid Glass Background
            LinearGradientBrush bg = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0.9, 1)
            };
            bg.GradientStops.Add(new GradientStop(WpfColor.FromArgb(174, 20, 24, 34), 0.0));
            bg.GradientStops.Add(new GradientStop(WpfColor.FromArgb(192, 12, 14, 22), 0.55));
            bg.GradientStops.Add(new GradientStop(WpfColor.FromArgb(204, 8, 10, 16), 1.0));
            clipRoot.Children.Add(new Border { Background = bg, IsHitTestVisible = false });

            // Adaptive Album Color Aura
            _lyricsGlowStop0 = new GradientStop(WpfColor.FromArgb(88, DefaultAccentColor.R, DefaultAccentColor.G, DefaultAccentColor.B), 0.0);
            _lyricsGlowStop1 = new GradientStop(WpfColor.FromArgb(30, DefaultAccentColor.R, DefaultAccentColor.G, DefaultAccentColor.B), 0.5);
            RadialGradientBrush aura = new RadialGradientBrush
            {
                Center = new Point(0.15, 0.85),
                GradientOrigin = new Point(0.12, 0.90),
                RadiusX = 0.85,
                RadiusY = 0.90
            };
            aura.GradientStops.Add(_lyricsGlowStop0);
            aura.GradientStops.Add(_lyricsGlowStop1);
            aura.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 0, 0, 0), 1.0));
            clipRoot.Children.Add(new Border { Background = aura, IsHitTestVisible = false });

            // Frosted Noise
            clipRoot.Children.Add(new Border { Background = _frostNoiseBrush, IsHitTestVisible = false });

            // Top Glass Meniscus
            LinearGradientBrush meniscus = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            meniscus.GradientStops.Add(new GradientStop(WpfColor.FromArgb(66, 255, 255, 255), 0.0));
            meniscus.GradientStops.Add(new GradientStop(WpfColor.FromArgb(18, 232, 245, 255), 0.45));
            meniscus.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 255, 255, 255), 1.0));
            clipRoot.Children.Add(new Border { Height = 36, VerticalAlignment = VerticalAlignment.Top, Background = meniscus, IsHitTestVisible = false });

            // Inner 3D Glass Bevel
            LinearGradientBrush bevel = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            bevel.GradientStops.Add(new GradientStop(WpfColor.FromArgb(82, 255, 255, 255), 0.0));
            bevel.GradientStops.Add(new GradientStop(WpfColor.FromArgb(12, 255, 255, 255), 0.5));
            bevel.GradientStops.Add(new GradientStop(WpfColor.FromArgb(34, 195, 224, 255), 1.0));
            clipRoot.Children.Add(new Border
            {
                Margin = new Thickness(0.5),
                CornerRadius = new CornerRadius(LyricsCardRadius - 2),
                BorderBrush = bevel,
                BorderThickness = new Thickness(1.0),
                IsHitTestVisible = false
            });

            // 3-Line Karaoke Lyrics Stack
            _lyricsScrollTransform = new TranslateTransform(0, 0);
            _lyricsLinesHost = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 8, 16, 8),
                RenderTransform = _lyricsScrollTransform
            };

            DropShadowEffect activeGlow = new DropShadowEffect
            {
                Color = WpfColor.FromRgb(220, 235, 255),
                BlurRadius = 10,
                ShadowDepth = 0,
                Opacity = 0.55
            };

            _txtLyricPrev = new TextBlock
            {
                Text = "",
                FontSize = 11.0,
                Foreground = new SolidColorBrush(WpfColor.FromArgb(115, 210, 220, 238)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 3)
            };

            _txtLyricCurr = new TextBlock
            {
                Text = "",
                FontSize = 14.0,
                FontWeight = FontWeights.Bold,
                Foreground = WpfBrushes.White,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 38,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Left,
                Effect = activeGlow,
                Margin = new Thickness(0, 1, 0, 3)
            };

            _txtLyricNext = new TextBlock
            {
                Text = "",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(WpfColor.FromArgb(158, 218, 228, 245)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Left
            };

            _lyricsLinesHost.Children.Add(_txtLyricPrev);
            _lyricsLinesHost.Children.Add(_txtLyricCurr);
            _lyricsLinesHost.Children.Add(_txtLyricNext);

            clipRoot.Children.Add(_lyricsLinesHost);
            _lyricsCard.Child = clipRoot;
        }

        private void UpdateKaraokePlacement()
        {
            if (_lyricsCard == null) return;
            // If dragged near top of screen, flip karaoke card BELOW the pill!
            bool showBelow = Top < 10;
            if (showBelow)
            {
                _topLyricsRow.Height = new GridLength(0);
                _bottomLyricsRow.Height = new GridLength(LyricsSlotHeight);
                Grid.SetRow(_lyricsCard, 2);
                _lyricsCard.VerticalAlignment = VerticalAlignment.Top;
                _lyricsCard.Margin = new Thickness(CapsuleLeft, 6, 0, 0);
            }
            else
            {
                _topLyricsRow.Height = new GridLength(LyricsSlotHeight);
                _bottomLyricsRow.Height = new GridLength(0);
                Grid.SetRow(_lyricsCard, 0);
                _lyricsCard.VerticalAlignment = VerticalAlignment.Bottom;
                _lyricsCard.Margin = new Thickness(CapsuleLeft, 0, 0, 6);
            }
        }

        private void ShowKaraokeCard(bool immediate)
        {
            if (!_lyricsEnabled || _currentLyrics == null || _currentLyrics.Lines.Count == 0)
            {
                HideKaraokeCard(immediate);
                return;
            }

            if (_lyricsPanelShown && !immediate)
                return;

            UpdateKaraokePlacement();
            _lyricsCard.Visibility = Visibility.Visible;
            _lyricsPanelShown = true;

            if (immediate)
            {
                _lyricsSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                _lyricsCard.BeginAnimation(UIElement.OpacityProperty, null);
                _lyricsSlideTransform.Y = 0;
                _lyricsCard.Opacity = 1;
                return;
            }

            bool isBelow = Grid.GetRow(_lyricsCard) == 2;
            DoubleAnimation slideY = new DoubleAnimation
            {
                From = isBelow ? -72 : 72,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(520),
                EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut }
            };
            DoubleAnimation fadeIn = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(360),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            _lyricsSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideY);
            _lyricsCard.BeginAnimation(UIElement.OpacityProperty, fadeIn);
        }

        private void HideKaraokeCard(bool immediate)
        {
            if (!_lyricsPanelShown && _lyricsCard.Visibility == Visibility.Collapsed) return;
            _lyricsPanelShown = false;

            if (immediate)
            {
                _lyricsSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                _lyricsCard.BeginAnimation(UIElement.OpacityProperty, null);
                _lyricsCard.Opacity = 0;
                _lyricsCard.Visibility = Visibility.Collapsed;
                return;
            }

            bool isBelow = Grid.GetRow(_lyricsCard) == 2;
            DoubleAnimation slideY = new DoubleAnimation
            {
                From = 0,
                To = isBelow ? -72 : 72,
                Duration = TimeSpan.FromMilliseconds(340),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            DoubleAnimation fadeOut = new DoubleAnimation
            {
                From = _lyricsCard.Opacity,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(260)
            };
            fadeOut.Completed += (s, e) =>
            {
                if (!_lyricsPanelShown)
                    _lyricsCard.Visibility = Visibility.Collapsed;
            };
            _lyricsSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideY);
            _lyricsCard.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        }

        private WpfContextMenu CreateContextMenu()
        {
            WpfContextMenu menu = new WpfContextMenu
            {
                Background = new SolidColorBrush(WpfColor.FromRgb(22, 24, 30)),
                Foreground = WpfBrushes.White,
                BorderBrush = new SolidColorBrush(WpfColor.FromRgb(64, 72, 88)),
                BorderThickness = new Thickness(1)
            };

            MenuItem miLyrics = new MenuItem
            {
                Header = "🎤 Текст песни (Караоке)",
                IsCheckable = true,
                IsChecked = _lyricsEnabled,
                Foreground = WpfBrushes.White
            };
            miLyrics.Click += (s, e) =>
            {
                _lyricsEnabled = miLyrics.IsChecked;
                if (_lyricsEnabled && _isFlownIn) ShowKaraokeCard(false);
                else HideKaraokeCard(false);
            };
            menu.Items.Add(miLyrics);

            MenuItem miAuto = new MenuItem
            {
                Header = "🚀 Автозагрузка (Папка Startup)",
                IsCheckable = true,
                IsChecked = Program.IsAutoStartEnabled(),
                Foreground = WpfBrushes.White
            };
            miAuto.Click += (s, e) =>
            {
                Program.SetAutoStart(miAuto.IsChecked);
            };
            menu.Items.Add(miAuto);

            MenuItem miTest = new MenuItem { Header = "🎬 Тест анимации (Демо трек)", Foreground = WpfBrushes.White };
            miTest.Click += (s, e) => TriggerTestAnimation();
            menu.Items.Add(miTest);

            MenuItem miReset = new MenuItem { Header = "📍 Сбросить позицию (в угол)", Foreground = WpfBrushes.White };
            miReset.Click += (s, e) => ResetPosition();
            menu.Items.Add(miReset);

            menu.Items.Add(new Separator { Background = new SolidColorBrush(WpfColor.FromRgb(48, 52, 64)) });

            MenuItem miExit = new MenuItem { Header = "❌ Выход", Foreground = new SolidColorBrush(WpfColor.FromRgb(245, 110, 118)) };
            miExit.Click += (s, e) => Application.Current.Shutdown();
            menu.Items.Add(miExit);

            return menu;
        }

        private void SetupVinylAnimation()
        {
            _rotationStoryboard = new Storyboard();
            DoubleAnimation spin = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = TimeSpan.FromSeconds(3.0),
                RepeatBehavior = RepeatBehavior.Forever
            };
            Storyboard.SetTarget(spin, _vinylDisc);
            Storyboard.SetTargetProperty(spin, new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
            _rotationStoryboard.Children.Add(spin);
        }

        private void PlayLiquidShimmer()
        {
            if (_shimmerTransform == null) return;
            DoubleAnimation sweep = new DoubleAnimation
            {
                From = -140,
                To = 360,
                Duration = TimeSpan.FromMilliseconds(950),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            _shimmerTransform.BeginAnimation(TranslateTransform.XProperty, sweep);
        }

        private void AnimateGlassAccentColor(WpfColor accent)
        {
            Duration dur = new Duration(TimeSpan.FromMilliseconds(600));
            _ambientGlowStop0.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WpfColor.FromArgb(115, accent.R, accent.G, accent.B), dur));
            _ambientGlowStop1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WpfColor.FromArgb(44, accent.R, accent.G, accent.B), dur));

            _lyricsGlowStop0.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WpfColor.FromArgb(95, accent.R, accent.G, accent.B), dur));
            _lyricsGlowStop1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WpfColor.FromArgb(32, accent.R, accent.G, accent.B), dur));

            WpfColor lightTint = WpfColor.FromRgb(
                (byte)Math.Min(255, 165 + accent.R * 90 / 255),
                (byte)Math.Min(255, 165 + accent.G * 90 / 255),
                (byte)Math.Min(255, 165 + accent.B * 90 / 255));
            _progressFillEndStop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(lightTint, dur));
            _progressGlowEffect.BeginAnimation(DropShadowEffect.ColorProperty, new ColorAnimation(accent, dur));
        }

        private WpfColor ExtractAccentColor(BitmapSource source)
        {
            try
            {
                TransformedBitmap scaled = new TransformedBitmap(source, new ScaleTransform(16.0 / source.PixelWidth, 16.0 / source.PixelHeight));
                FormatConvertedBitmap bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
                int width = bgra.PixelWidth;
                int height = bgra.PixelHeight;
                int stride = width * 4;
                byte[] pixels = new byte[height * stride];
                bgra.CopyPixels(pixels, stride, 0);

                double bestScore = -1;
                byte bestR = DefaultAccentColor.R;
                byte bestG = DefaultAccentColor.G;
                byte bestB = DefaultAccentColor.B;

                for (int i = 0; i < pixels.Length; i += 4)
                {
                    byte b = pixels[i];
                    byte g = pixels[i + 1];
                    byte r = pixels[i + 2];
                    byte a = pixels[i + 3];
                    if (a < 128) continue;

                    int max = Math.Max(r, Math.Max(g, b));
                    int min = Math.Min(r, Math.Min(g, b));
                    int chroma = max - min;
                    double lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;

                    if (lum < 0.14 || lum > 0.92) continue;

                    double score = chroma * (1.0 - Math.Abs(lum - 0.58));
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestR = r;
                        bestG = g;
                        bestB = b;
                    }
                }

                if (bestScore > 12)
                {
                    byte outR = (byte)Math.Min(255, (int)(bestR * 0.85 + 48));
                    byte outG = (byte)Math.Min(255, (int)(bestG * 0.85 + 48));
                    byte outB = (byte)Math.Min(255, (int)(bestB * 0.85 + 48));
                    return WpfColor.FromRgb(outR, outG, outB);
                }
            }
            catch { }

            return DefaultAccentColor;
        }

        private void StartSpinning()
        {
            _rotationStoryboard.Begin(this, true);
        }

        private void PauseSpinning()
        {
            try
            {
                _rotationStoryboard.Pause(this);
            }
            catch { }
        }

        private void ResumeSpinning()
        {
            try
            {
                _rotationStoryboard.Resume(this);
            }
            catch { }
        }

        public async void FlyIn()
        {
            _flyOutGraceTimer.Stop();

            if (_isFlownIn)
            {
                ResumeSpinning();
                _smoothTimelineTimer.Start();
                return;
            }

            if (_isFlyingInPending) return;
            _isFlyingInPending = true;

            // Briefly wait (up to 380ms) for lyrics fetch so pill & karaoke can fly in together if lyrics exist
            if (_lyricsEnabled && _currentLyrics == null && _activeLyricsFetchTask != null && !_activeLyricsFetchTask.IsCompleted)
            {
                try
                {
                    await Task.WhenAny(_activeLyricsFetchTask, Task.Delay(380));
                }
                catch { }
            }

            if (!_isFlyingInPending) return;
            _isFlyingInPending = false;
            _isFlownIn = true;

            if (_lyricsEnabled && _currentLyrics != null && _currentLyrics.Lines.Count > 0)
            {
                // Prepare karaoke card immediately so both fly in together from the right
                ShowKaraokeCard(true);
            }
            else
            {
                HideKaraokeCard(true);
            }

            DoubleAnimation slide = new DoubleAnimation
            {
                From = 420,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(520),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            _slideTransform.BeginAnimation(TranslateTransform.XProperty, slide);
            StartSpinning();
            _smoothTimelineTimer.Start();
            PlayLiquidShimmer();
        }

        public void FlyOut()
        {
            _flyOutGraceTimer.Stop();
            _isFlyingInPending = false;
            if (!_isFlownIn) return;
            _isFlownIn = false;

            DoubleAnimation slide = new DoubleAnimation
            {
                From = 0,
                To = 420,
                Duration = TimeSpan.FromMilliseconds(420),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            slide.Completed += (s, e) =>
            {
                if (!_isFlownIn)
                {
                    PauseSpinning();
                    _smoothTimelineTimer.Stop();
                    HideKaraokeCard(true);
                }
            };
            _slideTransform.BeginAnimation(TranslateTransform.XProperty, slide);
        }

        private void ScheduleFlyOutWithGrace()
        {
            _isFlyingInPending = false;
            PauseSpinning();
            _smoothTimelineTimer.Stop();

            if (_isFlownIn)
            {
                _flyOutGraceTimer.Stop();
                _flyOutGraceTimer.Start();
            }
        }

        public void ToggleVisibility()
        {
            if (_isFlownIn)
                FlyOut();
            else
                FlyIn();
        }

        public void ResetPosition()
        {
            Rect workArea = SystemParameters.WorkArea;
            Left = workArea.Right - Width - 18;
            Top = workArea.Bottom - Height - 18;
            UpdateKaraokePlacement();
        }

        public void SetTrackInfo(TrackInfo info)
        {
            Dispatcher.Invoke(() =>
            {
                _txtTitle.Text = string.IsNullOrEmpty(info.Title) ? "Неизвестный трек" : info.Title;
                _txtArtist.Text = string.IsNullOrEmpty(info.Artist) ? "Неизвестный автор" : info.Artist;

                WpfColor accent = WpfColor.FromRgb(220, 62, 108);

                if (info.ThumbnailBytes != null && info.ThumbnailBytes.Length > 0)
                {
                    try
                    {
                        using (MemoryStream ms = new MemoryStream(info.ThumbnailBytes))
                        {
                            BitmapImage bi = new BitmapImage();
                            bi.BeginInit();
                            bi.CacheOption = BitmapCacheOption.OnLoad;
                            bi.StreamSource = ms;
                            bi.EndInit();
                            bi.Freeze();
                            _coverBrush.ImageSource = bi;
                            _coverLabel.Fill = _coverBrush;
                            accent = ExtractAccentColor(bi);
                        }
                    }
                    catch
                    {
                        _coverLabel.Fill = _defaultCoverBrush;
                    }
                }
                else
                {
                    _coverLabel.Fill = _defaultCoverBrush;
                }

                AnimateGlassAccentColor(accent);
                PlayLiquidShimmer();

                _isPlaying = info.IsPlaying;

                // Start lyrics fetch BEFORE FlyIn so FlyIn can synchronize with it
                _activeLyricsFetchTask = StartLyricsFetchAsync(info.Title, info.Artist, info.Duration);

                if (info.IsPlaying)
                {
                    FlyIn();
                    ResumeSpinning();
                }
                else
                {
                    ScheduleFlyOutWithGrace();
                }
            });
        }

        private async Task StartLyricsFetchAsync(string title, string artist, TimeSpan duration)
        {
            if (_lyricsCts != null)
            {
                _lyricsCts.Cancel();
                _lyricsCts.Dispose();
            }
            _lyricsCts = new CancellationTokenSource();
            CancellationToken ct = _lyricsCts.Token;

            _currentLyrics = null;
            _lastActiveLyricIndex = -2;

            // Keep existing karaoke panel visible for a 2s grace period while waiting for next track lyrics
            if (_isFlownIn && _lyricsPanelShown)
            {
                _lyricsHideGraceTimer.Stop();
                _lyricsHideGraceTimer.Start();
            }

            LyricsData data = await _lyricsManager.FetchLyricsAsync(title, artist, duration, ct);
            if (ct.IsCancellationRequested) return;

            if (data != null && data.Lines != null && data.Lines.Count > 0)
            {
                _lyricsHideGraceTimer.Stop();
                _currentLyrics = data;
                _lastActiveLyricIndex = -2;
                UpdateKaraokeLine(GetEffectivePosition());
                // If the pill is already on screen (e.g. previous song had no lyrics), emerge out of the pill!
                if (_isFlownIn && _lyricsEnabled)
                    ShowKaraokeCard(false);
            }
        }

        public void SetPlaybackState(bool isPlaying)
        {
            Dispatcher.Invoke(() =>
            {
                _isPlaying = isPlaying;
                if (isPlaying)
                {
                    _lastUpdateMoment = DateTime.Now;
                    FlyIn();
                    ResumeSpinning();
                    _smoothTimelineTimer.Start();
                }
                else
                {
                    ScheduleFlyOutWithGrace();
                }
            });
        }

        public void SetTimeline(TimeSpan pos, TimeSpan dur)
        {
            Dispatcher.Invoke(() =>
            {
                _currentPosition = pos;
                _duration = dur;
                _lastUpdateMoment = DateTime.Now;

                UpdateLiveTimeline();
            });
        }

        private TimeSpan GetEffectivePosition()
        {
            TimeSpan displayPos = _currentPosition;
            if (_isPlaying && _lastUpdateMoment != DateTime.MinValue)
            {
                TimeSpan delta = DateTime.Now - _lastUpdateMoment;
                displayPos = _currentPosition + delta;
                if (_duration.TotalSeconds > 0 && displayPos > _duration)
                    displayPos = _duration;
                if (displayPos < TimeSpan.Zero)
                    displayPos = TimeSpan.Zero;
            }
            return displayPos;
        }

        private void UpdateLiveTimeline()
        {
            TimeSpan displayPos = GetEffectivePosition();

            if (_duration.TotalSeconds > 0)
            {
                _txtTime.Text = string.Format("{0:mm\\:ss} / {1:mm\\:ss}", displayPos, _duration);
                double trackWidth = (_barTrack != null && _barTrack.ActualWidth > 0) ? _barTrack.ActualWidth : ProgressMaxWidth;
                double fraction = Math.Max(0, Math.Min(1, displayPos.TotalSeconds / _duration.TotalSeconds));
                double fillWidth = trackWidth * fraction;
                _progressBarFill.Width = fillWidth;

                if (_progressOrb != null)
                {
                    _progressOrb.Visibility = fillWidth > 2 ? Visibility.Visible : Visibility.Collapsed;
                    _progressOrb.Margin = new Thickness(fillWidth - 3.25, 0, 0, 0);
                }
            }
            else
            {
                _txtTime.Text = "";
                _progressBarFill.Width = 0;
                if (_progressOrb != null)
                    _progressOrb.Visibility = Visibility.Collapsed;
            }

            UpdateKaraokeLine(displayPos);
        }

        private void UpdateKaraokeLine(TimeSpan displayPos)
        {
            if (_currentLyrics == null || _currentLyrics.Lines == null || _currentLyrics.Lines.Count == 0)
                return;

            List<LyricLine> lines = _currentLyrics.Lines;
            TimeSpan lookahead = displayPos + TimeSpan.FromMilliseconds(200);

            int activeIdx = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Time <= lookahead)
                    activeIdx = i;
                else
                    break;
            }

            if (activeIdx == _lastActiveLyricIndex) return;
            _lastActiveLyricIndex = activeIdx;

            string prevText = (activeIdx > 0) ? lines[activeIdx - 1].Text : "";
            string currText = (activeIdx >= 0) ? lines[activeIdx].Text : "♪  ♪  ♪";
            string nextText = (activeIdx + 1 < lines.Count) ? lines[activeIdx + 1].Text : "";

            _txtLyricPrev.Text = prevText;
            _txtLyricCurr.Text = currText;
            _txtLyricNext.Text = nextText;

            _txtLyricPrev.Visibility = string.IsNullOrEmpty(prevText) ? Visibility.Collapsed : Visibility.Visible;
            _txtLyricNext.Visibility = string.IsNullOrEmpty(nextText) ? Visibility.Collapsed : Visibility.Visible;

            // Smooth, gentle Yandex Music-style upward glide & crossfade
            DoubleAnimation roll = new DoubleAnimation
            {
                From = 22,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(480),
                EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut }
            };
            DoubleAnimation fadePrev = new DoubleAnimation
            {
                From = 0.4,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(420),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            DoubleAnimation fadeCurr = new DoubleAnimation
            {
                From = 0.3,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(440),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            DoubleAnimation fadeNext = new DoubleAnimation
            {
                From = 0.1,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(480),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            _lyricsScrollTransform.BeginAnimation(TranslateTransform.YProperty, roll);
            _txtLyricPrev.BeginAnimation(UIElement.OpacityProperty, fadePrev);
            _txtLyricCurr.BeginAnimation(UIElement.OpacityProperty, fadeCurr);
            _txtLyricNext.BeginAnimation(UIElement.OpacityProperty, fadeNext);
        }

        public void TriggerTestAnimation()
        {
            TrackInfo demo = new TrackInfo
            {
                Title = "NaNaNa",
                Artist = "Aarne, Toxi$, OG Buda",
                Album = "AA LANGUAGE 2",
                SourceApp = "Яндекс Музыка",
                IsPlaying = true,
                Position = TimeSpan.FromMinutes(1).Add(TimeSpan.FromSeconds(14)),
                Duration = TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(55))
            };

            SetTrackInfo(demo);
            if (_lyricsCts != null) { _lyricsCts.Cancel(); }
            _currentLyrics = new LyricsData
            {
                IsSynced = true,
                Source = "Demo",
                Lines = new List<LyricLine>
                {
                    new LyricLine { Time = TimeSpan.FromSeconds(68), Text = "Я кручу винил на рабочем столе" },
                    new LyricLine { Time = TimeSpan.FromSeconds(72), Text = "NaNaNa — эта ночь только для нас" },
                    new LyricLine { Time = TimeSpan.FromSeconds(78), Text = "Сквозь жидкое стекло играет бит" }
                }
            };
            _lastActiveLyricIndex = -2;
            SetTimeline(demo.Position, demo.Duration);
            _activeLyricsFetchTask = Task.FromResult(true);
            FlyIn();
            ResumeSpinning();
            if (_isFlownIn) ShowKaraokeCard(true);
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            await _media.InitializeAsync();
            _media.TrackChanged += SetTrackInfo;
            _media.PlaybackStateChanged += SetPlaybackState;
            _media.TimelineUpdated += SetTimeline;

            _pollTimer.Start();
        }

        protected override void OnClosed(EventArgs e)
        {
            _pollTimer.Stop();
            _smoothTimelineTimer.Stop();
            _flyOutGraceTimer.Stop();
            _lyricsHideGraceTimer.Stop();
            if (_lyricsCts != null) _lyricsCts.Cancel();
            base.OnClosed(e);
        }
    }

    // ==========================================
    // 5. PROGRAM ENTRY POINT & SYSTEM TRAY
    // ==========================================
    public class Program : Application
    {
        private static Mutex _appMutex;
        private NotifyIcon _trayIcon;
        private MainWindow _mainWindow;
        private MediaManager _mediaManager;

        private static string GetStartupShortcutPath()
        {
            string startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            return System.IO.Path.Combine(startupFolder, "VinylNowPlaying.lnk");
        }

        public static bool IsAutoStartEnabled()
        {
            return File.Exists(GetStartupShortcutPath());
        }

        public static void SetAutoStart(bool enable)
        {
            try
            {
                string shortcutPath = GetStartupShortcutPath();
                if (enable)
                {
                    Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                    if (shellType != null)
                    {
                        object shell = Activator.CreateInstance(shellType);
                        object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                        Type scType = shortcut.GetType();
                        string exePath = Process.GetCurrentProcess().MainModule.FileName;
                        scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exePath });
                        scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { System.IO.Path.GetDirectoryName(exePath) });
                        scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "Vinyl Now Playing Widget" });
                        scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                    }
                }
                else
                {
                    if (File.Exists(shortcutPath))
                    {
                        File.Delete(shortcutPath);
                    }
                }
            }
            catch { }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            bool createdNew;
            _appMutex = new Mutex(true, "VinylNowPlaying_SingleInstance_Mutex_98741", out createdNew);
            if (!createdNew)
            {
                MessageBox.Show(
                    "Vinyl Now Playing уже запущен!\nИщите значок пластинки в трее Windows (возле часов).",
                    "Vinyl Now Playing",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (!IsAutoStartEnabled())
            {
                SetAutoStart(true);
            }

            Program app = new Program();
            app.Run();
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            _mediaManager = new MediaManager();
            _mainWindow = new MainWindow(_mediaManager);
            _mainWindow.Show();

            SetupTrayIcon();

            if (e.Args.Length > 0 && e.Args[0].Equals("--test", StringComparison.OrdinalIgnoreCase))
            {
                _mainWindow.TriggerTestAnimation();
            }
        }

        private void SetupTrayIcon()
        {
            _trayIcon = new NotifyIcon();

            try
            {
                if (File.Exists("assets\\app.ico"))
                {
                    _trayIcon.Icon = new Icon("assets\\app.ico");
                }
                else if (File.Exists("app.ico"))
                {
                    _trayIcon.Icon = new Icon("app.ico");
                }
                else
                {
                    _trayIcon.Icon = SystemIcons.Application;
                }
            }
            catch
            {
                _trayIcon.Icon = SystemIcons.Application;
            }

            _trayIcon.Text = "Vinyl Now Playing - Виджет пластинки";
            _trayIcon.Visible = true;

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.BackColor = System.Drawing.Color.FromArgb(24, 26, 32);
            menu.ForeColor = System.Drawing.Color.White;
            menu.ShowImageMargin = false;

            ToolStripMenuItem itemToggle = new ToolStripMenuItem("Показать / Скрыть виджет");
            itemToggle.Click += (s, e) => _mainWindow.ToggleVisibility();
            menu.Items.Add(itemToggle);

            ToolStripMenuItem itemAuto = new ToolStripMenuItem("🚀 Автозагрузка (Папка Startup)");
            itemAuto.CheckOnClick = true;
            itemAuto.Checked = IsAutoStartEnabled();
            itemAuto.CheckedChanged += (s, e) => SetAutoStart(itemAuto.Checked);
            menu.Items.Add(itemAuto);

            ToolStripMenuItem itemTest = new ToolStripMenuItem("🎬 Тест анимации (Демо трек)");
            itemTest.Click += (s, e) => _mainWindow.TriggerTestAnimation();
            menu.Items.Add(itemTest);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem itemReset = new ToolStripMenuItem("📍 Сбросить позицию (в угол)");
            itemReset.Click += (s, e) => _mainWindow.ResetPosition();
            menu.Items.Add(itemReset);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem itemExit = new ToolStripMenuItem("❌ Выход");
            itemExit.ForeColor = System.Drawing.Color.FromArgb(255, 120, 120);
            itemExit.Click += (s, e) => Shutdown();
            menu.Items.Add(itemExit);

            _trayIcon.ContextMenuStrip = menu;

            _trayIcon.DoubleClick += (s, e) => _mainWindow.ToggleVisibility();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            if (_appMutex != null)
            {
                _appMutex.ReleaseMutex();
                _appMutex.Dispose();
            }
            base.OnExit(e);
        }
    }
}
