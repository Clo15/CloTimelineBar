using System.Collections;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using KKAPI.Studio.SaveLoad;
using UILib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using TL = Timeline.Timeline;

namespace CloTimelineBar
{
    /// <summary>
    /// Play/pause and a seek track along the bottom of the screen, so Timeline can be driven without
    /// opening its window.
    /// </summary>
    [BepInPlugin(GUID, "Clo Timeline Bar", Version)]
    [BepInProcess("CharaStudio")]
    [BepInDependency(TimelineGUID, BepInDependency.DependencyFlags.HardDependency)]
    public class CloTimelineBar : BaseUnityPlugin
    {
        public const string GUID = "clo.timelinebar";
        public const string Version = "1.2.0";

        private const string TimelineGUID = "com.joan6694.illusionplugins.timeline";
        private const string PlayButtonsPath = "Buttons/Play Buttons/";
        private const string StudioCanvasName = "Canvas Main Menu";

        private const float BarHeight = 20f;
        private const float IconSize = 18f;
        private const float Gap = 4f;
        private const float TimeWidth = 74f;
        private const float TrackInset = 5f;
        private const float HandleWidth = 4f;
        // Less than half a pixel of track, so a long timeline doesn't redraw the bar for nothing.
        private const float SeekStep = 0.00025f;
        private const float LabelInterval = 1f / 15f;
        // Timeline rebuilds its interpolables in ExecuteDelayed2(..., 20) off its own ExtendedSave hook,
        // clearing the old ones first, so anything read before frame 20 sees an empty list.
        private const int RescanDelayFrames = 30;

        // Timeline's camera tracks: the free camera, and which camera object the view goes through.
        private static readonly HashSet<string> CameraIds = new HashSet<string>
        {
            "cameraOPos", "cameraORot", "cameraOZoom", "cameraFOV", "cameraPos", "cameraRot",
            "cameraActive"
        };

        private static readonly Color IdleTint = new Color(1f, 1f, 1f, 0.62f);
        private static readonly Color OffTint = new Color(1f, 1f, 1f, 0.4f);
        private static readonly Color PressedTint = new Color(0.75f, 0.75f, 0.75f, 1f);
        private static readonly Color TrackColor = new Color(1f, 1f, 1f, 0.16f);
        private static readonly Color FillColor = new Color(1f, 1f, 1f, 0.5f);
        private static readonly Color TextColor = new Color(1f, 1f, 1f, 0.75f);

        private ConfigEntry<bool> _show;
        private ConfigEntry<float> _opacity;
        private ConfigEntry<int> _widthPercent;
        private ConfigEntry<int> _horizontalPercent;
        private ConfigEntry<int> _bottomOffset;

        private GameObject _root;
        private GameObject _studioUI;
        private CanvasGroup _group;
        private RectTransform _bar;
        private Slider _seek;
        private Text _timeText;
        private RawImage _playIcon;
        private Texture _playTexture;
        private Texture _pauseTexture;
        private Button _cameraButton;
        private Image _cameraIcon;
        private Sprite _cameraOnSprite;
        private Sprite _cameraOffSprite;

        private bool _studioUIVisible = true;
        private bool _cameraShown;
        private bool _cameraOn;
        private bool _hasTimelineData;
        private bool _writingSlider;
        private bool _lastPlaying;
        private int _lastTime = -1;
        private int _lastDuration = -1;
        private float _nextLabelTime;
        private string _durationSuffix = string.Empty;

        private readonly List<Timeline.Interpolable> _cameraTracks = new List<Timeline.Interpolable>();
        // What the camera button switched off, so switching back on restores that and nothing else.
        private readonly List<Timeline.Interpolable> _switchedOffTracks = new List<Timeline.Interpolable>();
        private Studio.OCICamera _switchedOffCamera;

        internal void Awake()
        {
            _show = Config.Bind("General", "Show bar", true,
                "Show the transport bar at the bottom of the screen.");

            _opacity = Config.Bind("General", "Opacity", 0.85f, new ConfigDescription(
                "How solid the bar looks. Buttons still work at any value.",
                new AcceptableValueRange<float>(0.1f, 1f)));

            _widthPercent = Config.Bind("General", "Width", 80, new ConfigDescription(
                "Width of the bar as a percentage of the screen.",
                new AcceptableValueRange<int>(20, 100)));

            _horizontalPercent = Config.Bind("General", "Horizontal position", 50, new ConfigDescription(
                "Where the bar sits across the screen: 0 is hard left, 50 centred, 100 hard right. " +
                "Move it right to clear the studio menus down the left side.",
                new AcceptableValueRange<int>(0, 100)));

            _bottomOffset = Config.Bind("General", "Distance from bottom", 0, new ConfigDescription(
                "Pixels between the bar and the bottom edge of the screen. Negative pushes it off the edge.",
                new AcceptableValueRange<int>(-16, 400)));

            _show.SettingChanged += (s, e) => Apply();
            _opacity.SettingChanged += (s, e) => Apply();
            _widthPercent.SettingChanged += (s, e) => Apply();
            _horizontalPercent.SettingChanged += (s, e) => Apply();
            _bottomOffset.SettingChanged += (s, e) => Apply();

            StartCoroutine(BuildWhenTimelineReady());
        }

        private IEnumerator BuildWhenTimelineReady()
        {
            while (Studio.Studio.Instance == null || TL.MainWindowRectTransform == null)
                yield return null;

            var window = TL.MainWindowRectTransform;
            _playTexture = IconOf(window, "Play");
            _pauseTexture = IconOf(window, "Pause");

            if (_playTexture == null || _pauseTexture == null)
            {
                Logger.LogError("Could not read the Play/Pause icons from '" + PlayButtonsPath +
                                "' in the Timeline window, so the bar was not created.");
                yield break;
            }

            _studioUI = FindStudioCanvas();
            if (_studioUI == null)
                Logger.LogWarning("Studio canvas '" + StudioCanvasName + "' was not found, so the bar will " +
                                  "stay on screen when the rest of the interface is hidden.");

            Build();
            Apply();
        }

        // Timeline's transport icons are Texture2D on a RawImage, not sprites on an Image.
        private static Texture IconOf(Transform window, string buttonName)
        {
            var button = window.Find(PlayButtonsPath + buttonName);
            if (button == null)
                return null;

            foreach (var graphic in button.GetComponentsInChildren<RawImage>(true))
                if (graphic.texture != null)
                    return graphic.texture;

            return null;
        }

        private static GameObject FindStudioCanvas()
        {
            foreach (var canvas in FindObjectsOfType<Canvas>())
                if (canvas.name == StudioCanvasName)
                    return canvas.gameObject;

            return null;
        }

        private void Build()
        {
            UIUtility.Init();

            var canvas = UIUtility.CreateNewUISystem("CloTimelineBarCanvas");
            canvas.sortingOrder = 900;
            _root = canvas.gameObject;
            _group = _root.AddComponent<CanvasGroup>();

            _bar = UIUtility.CreateNewUIObject("Bar", canvas.transform);
            _bar.pivot = new Vector2(0.5f, 0f);

            _cameraOnSprite = BuildCameraSprite(false);
            _cameraOffSprite = BuildCameraSprite(true);
            _cameraButton = CreateButton("Camera", ToggleCamera, out _cameraIcon);
            CreateButton("PlayPause", TL.Play, out _playIcon);
            _playIcon.texture = _playTexture;

            CreateSeekTrack();
            CreateTimeLabel();

            StudioSaveLoadApi.SceneLoad += OnSceneLoad;
            _cameraButton.gameObject.SetActive(false);
            LayoutControls(false);
            ShowCameraState(false);
            Rescan();
        }

        // Play slides left and the track grows when there is no camera button to make room for.
        private void LayoutControls(bool cameraVisible)
        {
            _playIcon.rectTransform.anchoredPosition = new Vector2(cameraVisible ? Gap * 2f + IconSize : Gap, 0f);

            float trackLeft = cameraVisible ? Gap * 3f + IconSize * 2f : Gap * 2f + IconSize;
            var rect = (RectTransform)_seek.transform;
            rect.offsetMin = new Vector2(trackLeft, TrackInset);
        }

        private Button CreateButton<T>(string name, UnityAction onClick, out T graphic) where T : Graphic
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(T), typeof(Button));

            var rect = (RectTransform)go.transform;
            rect.SetParent(_bar, false);
            rect.anchorMin = new Vector2(0f, 0.5f);
            rect.anchorMax = new Vector2(0f, 0.5f);
            rect.pivot = new Vector2(0f, 0.5f);
            rect.sizeDelta = new Vector2(IconSize, IconSize);
            rect.anchoredPosition = new Vector2(Gap, 0f);

            graphic = go.GetComponent<T>();

            var button = go.GetComponent<Button>();
            button.targetGraphic = graphic;
            button.navigation = NoNavigation;

            var colors = button.colors;
            colors.normalColor = IdleTint;
            colors.highlightedColor = Color.white;
            colors.pressedColor = PressedTint;
            button.colors = colors;
            button.onClick.AddListener(onClick);

            return button;
        }

        // A control that can be navigated to stays selected after a click, and then takes the arrow
        // keys and Enter / Space from the studio.
        private static Navigation NoNavigation
        {
            get { return new Navigation { mode = Navigation.Mode.None }; }
        }

        // Camcorder seen from the side: rounded body, gap, flared lens. Timeline ships no camera art, so
        // this is generated. White, because the button's colour tint supplies the shade. The gap between
        // body and lens is what keeps the two masses distinguishable once scaled down to 18px. The off
        // version is struck through, with a clear edge so the line still reads against the body.
        private static Sprite BuildCameraSprite(bool struckOut)
        {
            const int size = 64;
            var pixels = new Color32[size * size];
            var opaque = new Color32(255, 255, 255, 255);
            var clear = new Color32(255, 255, 255, 0);

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool body = x >= 3 && x <= 38 && y >= 17 && y <= 46;
                    if (body)
                    {
                        int cornerX = x < 8 ? 8 - x : (x > 33 ? x - 33 : 0);
                        int cornerY = y < 22 ? 22 - y : (y > 41 ? y - 41 : 0);
                        if (cornerX > 0 && cornerY > 0 && cornerX + cornerY > 6)
                            body = false;
                    }

                    bool lens = false;
                    if (x >= 44 && x <= 61)
                    {
                        float half = 6f + (x - 44) * 0.62f;
                        lens = Mathf.Abs(y - 31.5f) <= half;
                    }

                    bool filled = body || lens;
                    if (struckOut)
                    {
                        float fromLine = Mathf.Abs(x - y) * 0.7071f;
                        if (fromLine <= 3f)
                            filled = x >= 6 && x <= 57;
                        else if (fromLine <= 7f)
                            filled = false;
                    }

                    pixels[y * size + x] = filled ? opaque : clear;
                }
            }

            var texture = new Texture2D(size, size, TextureFormat.ARGB32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            texture.SetPixels32(pixels);
            texture.Apply();

            return Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f));
        }

        // Off means the user has the view: the camera tracks stop (Interpolate() skips a disabled
        // interpolable outright, exactly like the checkbox on its row) and the studio's camera menu goes
        // to "-". On puts back only what off took away, so tracks the scene keeps disabled stay disabled.
        private void ToggleCamera()
        {
            var studio = Studio.Studio.Instance;

            if (IsCameraOn())
            {
                _switchedOffTracks.Clear();
                foreach (var track in _cameraTracks)
                {
                    if (!track.enabled)
                        continue;

                    track.enabled = false;
                    _switchedOffTracks.Add(track);
                }

                _switchedOffCamera = studio.ociCamera;
                if (_switchedOffCamera != null)
                    studio.ChangeCamera(_switchedOffCamera, false);
            }
            else
            {
                // Nothing remembered means the scene was saved with its camera off.
                bool remembered = _switchedOffTracks.Count > 0 || _switchedOffCamera != null;
                foreach (var track in remembered ? _switchedOffTracks : _cameraTracks)
                    track.enabled = true;

                if (StillInScene(_switchedOffCamera))
                    studio.ChangeCamera(_switchedOffCamera, true);

                ForgetSwitchedOff();
            }

            RefreshCameraButton();

            // Only the window's checkboxes are left stale by this, and only while it is open.
            if (TL.InterfaceVisible)
                TL.RefreshInterpolablesList();
        }

        private bool IsCameraOn()
        {
            if (Studio.Studio.Instance.ociCamera != null)
                return true;

            foreach (var track in _cameraTracks)
                if (track.enabled)
                    return true;

            return false;
        }

        private static bool StillInScene(Studio.OCICamera camera)
        {
            return camera != null && Studio.Studio.GetCtrlInfo(camera.objectInfo.dicKey) == camera;
        }

        private void ForgetSwitchedOff()
        {
            _switchedOffTracks.Clear();
            _switchedOffCamera = null;
        }

        // Reads the real state rather than remembering the last press, so the icon also follows the
        // studio's camera menu and the checkboxes in the Timeline window.
        private void RefreshCameraButton()
        {
            bool on = IsCameraOn();
            bool shown = on || _cameraTracks.Count > 0 || _switchedOffCamera != null;

            if (shown != _cameraShown)
            {
                _cameraShown = shown;
                _cameraButton.gameObject.SetActive(shown);
                LayoutControls(shown);
            }

            if (on != _cameraOn)
            {
                _cameraOn = on;
                ShowCameraState(on);
            }
        }

        private void ShowCameraState(bool on)
        {
            _cameraIcon.sprite = on ? _cameraOnSprite : _cameraOffSprite;

            var colors = _cameraButton.colors;
            colors.normalColor = on ? IdleTint : OffTint;
            _cameraButton.colors = colors;
        }

        private void OnSceneLoad(object sender, SceneLoadEventArgs e)
        {
            // An import adds to the scene, so what was switched off is still there to switch back on.
            if (e.Operation != SceneOperationKind.Import)
            {
                _cameraTracks.Clear();
                ForgetSwitchedOff();
            }

            StartCoroutine(RescanWhenSettled());
        }

        private IEnumerator RescanWhenSettled()
        {
            for (int i = 0; i < RescanDelayFrames; i++)
                yield return null;

            Rescan();
        }

        // keyframes is a SortedList, so Count is O(1); no LINQ and nothing boxed.
        private void Rescan()
        {
            _hasTimelineData = false;
            _cameraTracks.Clear();

            foreach (var interpolable in TL.GetAllInterpolables(false))
            {
                if (interpolable.keyframes.Count > 0)
                    _hasTimelineData = true;

                if (CameraIds.Contains(interpolable.id))
                    _cameraTracks.Add(interpolable);
            }

            RefreshVisibility();
            RefreshCameraButton();
        }

        // Normalised 0..1, so a duration change needs no maxValue bookkeeping.
        private void CreateSeekTrack()
        {
            _seek = UIUtility.CreateSlider("Seek", _bar);
            _seek.minValue = 0f;
            _seek.maxValue = 1f;
            _seek.wholeNumbers = false;
            _seek.navigation = NoNavigation;
            _seek.onValueChanged.AddListener(OnSeek);

            var rect = (RectTransform)_seek.transform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(Gap * 2f + IconSize, TrackInset);
            rect.offsetMax = new Vector2(-(TimeWidth + Gap), -TrackInset);

            var background = _seek.transform.Find("Background") as RectTransform;
            if (background != null)
            {
                Flatten(background.GetComponent<Image>(), TrackColor);
                background.offsetMin = new Vector2(background.offsetMin.x, -3f);
                background.offsetMax = new Vector2(background.offsetMax.x, 3f);
            }

            // DefaultControls insets these by half the handle width so the handle can't overflow the
            // ends, which leaves time 0 short of the left edge. The fill also carries 10 units of extra
            // width, which put its left end 5 units outside the track.
            if (_seek.fillRect != null)
            {
                InsetHorizontally(_seek.fillRect.parent as RectTransform, 0f);
                _seek.fillRect.sizeDelta = Vector2.zero;
                Flatten(_seek.fillRect.GetComponent<Image>(), FillColor);
            }

            // Stock handle is the round Knob sprite; flat, it is a narrow playhead. Its area is inset by
            // half its width so that it starts and ends flush with the track.
            if (_seek.handleRect != null)
            {
                InsetHorizontally(_seek.handleRect.parent as RectTransform, HandleWidth / 2f);
                Flatten(_seek.handleRect.GetComponent<Image>(), Color.white);
                _seek.handleRect.sizeDelta = new Vector2(HandleWidth, 0f);
            }
        }

        private void CreateTimeLabel()
        {
            _timeText = UIUtility.CreateText("Time", _bar, "0.00 / 0.00");
            _timeText.alignment = TextAnchor.MiddleRight;
            _timeText.resizeTextForBestFit = false;
            _timeText.horizontalOverflow = HorizontalWrapMode.Overflow;
            _timeText.fontSize = 12;
            _timeText.color = TextColor;

            var rect = _timeText.rectTransform;
            rect.anchorMin = new Vector2(1f, 0f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(1f, 0.5f);
            rect.sizeDelta = new Vector2(TimeWidth, 0f);
            rect.anchoredPosition = Vector2.zero;
        }

        private static void InsetHorizontally(RectTransform rect, float inset)
        {
            if (rect == null)
                return;

            rect.offsetMin = new Vector2(inset, rect.offsetMin.y);
            rect.offsetMax = new Vector2(-inset, rect.offsetMax.y);
        }

        // No sprite: the stock ones have soft, rounded ends that don't line up with each other.
        private static void Flatten(Image image, Color color)
        {
            if (image == null)
                return;

            image.sprite = null;
            image.color = color;
        }

        private void OnSeek(float normalised)
        {
            if (_writingSlider)
                return;

            TL.Seek(normalised * TL.duration);
        }

        private void Apply()
        {
            if (_root == null)
                return;

            RefreshVisibility();
            _group.alpha = _opacity.Value;

            // The bar spans `width` of the screen and slides across the leftover space, so position 50
            // lands centred whatever the width is, and 0 / 100 sit flush against either edge.
            float width = _widthPercent.Value / 100f;
            float left = _horizontalPercent.Value / 100f * (1f - width);
            _bar.anchorMin = new Vector2(left, 0f);
            _bar.anchorMax = new Vector2(left + width, 0f);
            _bar.sizeDelta = new Vector2(0f, BarHeight);
            _bar.anchoredPosition = new Vector2(0f, _bottomOffset.Value);
        }

        private void RefreshVisibility()
        {
            _root.SetActive(_show.Value && _studioUIVisible && _hasTimelineData);
        }

        internal void Update()
        {
            if (_root == null)
                return;

            bool studioVisible = _studioUI == null || _studioUI.activeSelf;
            if (studioVisible != _studioUIVisible)
            {
                _studioUIVisible = studioVisible;
                RefreshVisibility();
            }

            if (!_root.activeSelf)
                return;

            if (TL.isPlaying != _lastPlaying)
            {
                _lastPlaying = TL.isPlaying;
                _playIcon.texture = _lastPlaying ? _pauseTexture : _playTexture;
                // The colour Timeline's own toolbar button takes while playing.
                _playIcon.color = _lastPlaying ? Color.yellow : Color.white;
            }

            RefreshCameraButton();

            float duration = TL.duration;
            float playbackTime = TL.playbackTime;

            SyncSlider(duration > 0f ? Mathf.Clamp01(playbackTime / duration) : 0f);
            SyncTimeLabel(playbackTime, duration);
        }

        private void SyncSlider(float normalised)
        {
            if (Mathf.Abs(normalised - _seek.value) < SeekStep)
                return;

            _writingSlider = true;
            try
            {
                _seek.value = normalised;
            }
            finally
            {
                _writingSlider = false;
            }
        }

        // Compared as hundredths so a paused timeline builds no strings at all, and held to 15 a second
        // while playing, where the hundredths can't be read anyway.
        private void SyncTimeLabel(float playbackTime, float duration)
        {
            int time = Mathf.RoundToInt(playbackTime * 100f);
            int total = Mathf.RoundToInt(duration * 100f);
            if (time == _lastTime && total == _lastDuration)
                return;

            if (total != _lastDuration)
                FitTimeLabel(duration.ToString("0.00"));
            else if (_lastPlaying && Time.unscaledTime < _nextLabelTime)
                return;

            _nextLabelTime = Time.unscaledTime + LabelInterval;
            _lastTime = time;
            _lastDuration = total;
            _timeText.text = playbackTime.ToString("0.00") + _durationSuffix;
        }

        // Room for the longest time this duration can show, taken from the track. 100 seconds
        // already needs more than the default width.
        private void FitTimeLabel(string duration)
        {
            _durationSuffix = " / " + duration;
            _timeText.text = duration + _durationSuffix;

            float width = Mathf.Max(TimeWidth, Mathf.Ceil(_timeText.preferredWidth) + 2f);
            _timeText.rectTransform.sizeDelta = new Vector2(width, 0f);
            ((RectTransform)_seek.transform).offsetMax = new Vector2(-(width + Gap), -TrackInset);
        }

        internal void OnDestroy()
        {
            StudioSaveLoadApi.SceneLoad -= OnSceneLoad;

            if (_root != null)
                Destroy(_root);
        }
    }
}
