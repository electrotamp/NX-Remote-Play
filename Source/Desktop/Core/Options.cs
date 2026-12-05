using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NxRemotePlay.Client.Core
{
    public enum UsbLogLevel
    {
        Error,
        Warning,
        Debug,
        None
    }

    public enum SDLScaleMode
    {
        Linear,
        Nearest,
        Best
    }

    public enum SDLAudioMode
    {
        Compatible,
        Default,
        Auto
    }

    // A console saved on the Join page: a name chosen by the user plus its Session ID and Password (stored as plain text like LastRelayPassword).
    public class FavoriteConsole
    {
        public string Name = "";
        public string Id = "";
        public string Password = "";
    }

    public class Options
    {
        public bool UncapStreaming;
        public bool UncapGUI;
        // Desktop stream screen: mask the session ID, addresses and links on screen while true.
        public bool StreamerMode;
        // Show the received frame rate over the picture (also in fullscreen / with the interface hidden).
        public bool ShowFpsOverlay;
        public string RecordingsPath = DefaultPlatformVideoPath();
        // Record the stream exactly as received (no upscaling) instead of the picture as shown
        public bool RecordReceivedStream;
        public string ScreenshotsPath = DefaultPlatformPicturePath();
        public bool HideSerials;
        // The name this computer shows to a host it joins (empty: the computer's own name).
        public string ViewerNickname = "";
        // This desktop as a host: per-viewer Controls/HOME choices and trusted devices (Bridge/ViewerTrust.cs).
        public string ViewerPermissions = "";
        public string TrustedViewers = "";

        public bool PlayerHotkeys = true;
        // USB pictures shown at an even pace, like the Android app (Targets/Player/Streams.cs): up to 80 ms more delay.
        public bool SmoothPlayback = true;

        // (Windows only) Capture screenshots to clipboard by default
        public bool Windows_ScreenToClip = false;

        // Ffmpeg options
        public string? DecoderName;

        // SDL options
        public bool ForceSoftwareRenderer;
        public SDLScaleMode RendererScale = SDLScaleMode.Linear;
        // Picture upscaling on the graphics card (Upscaling/): Off = the normal stretch, Auto = the best method this card can run
        public NxRemotePlay.Client.Upscaling.UpscaleMethodId UpscaleMethod = NxRemotePlay.Client.Upscaling.UpscaleMethodId.Off;
        public int UpscaleStrength = 75;
        public int UpscaleDenoise;   // 0 = off; 1..100 = strength of the motion-guided noise reduction before upscaling
        public NxRemotePlay.Client.Upscaling.NeuralEngine UpscaleNeuralEngine = NxRemotePlay.Client.Upscaling.NeuralEngine.Auto;   // what runs the neural networks
        public int UpscaleOutputHeight;   // 0 = Auto (the window's size; a network doubles the stream's picture); 1080, 1440 or 2160 = the height drawn at, then fitted to the window
        public int UpscaleFrames;   // 0 = the stream's own rate; 2 = doubled by frame interpolation (Upscaling/FrameInterpolator)
        public string NeuralAutoLevels = "";   // "AI for games: Auto" starting levels, "card|engine|in-height|out-height=level;..." (NeuralAutoMethod)
        public SDLAudioMode AudioPlayerMode = SDLAudioMode.Auto;

        // Sysmodule options
        public StreamingOptions Streaming = new();

        // Debug settings
        public DebugOptions Debug = new();
        public bool UseSIMDAcceleration = true;

        // the volume streams start at; the desktop stores the last volume set during a stream here
        public int DefaultVolume = 40;

        // USB video bitrate in kbps, 0 = Auto; sent to the console during the stream (USB control operation 10)
        public int UsbBitrateKbps;

        public bool ControllerInput = true;

        // What the controller's Guide button does while streaming (Home on the Switch, or switch between playing and controlling the app).
        public GuideButtonMode GuideButton = GuideButtonMode.Home;

        // Remember connection details for reconnecting. The short per-session password
        // is stored as plain text in the user's local settings file.
        public string LastRelayServer = "";
        // Server selection: true = default server, false = CustomServer. null = never chosen
        // (older settings): derived from LastRelayServer. See ServerAddress.
        public bool? UseDefaultServer = null;
        public string CustomServer = "";
        public string LastRelayId = "";
        public string LastRelayPassword = "";
        public List<FavoriteConsole> Favorites = new();
        public bool DesktopAutoUsb = true;
        public bool DesktopGamepad = true;
        public bool DesktopBrowserSharing = true;
        public int DesktopBrowserPort = 8443;
        public bool DesktopBrowserPublicSharing = true;
        public bool DesktopBrowserRouterMapping = true;
        public int DesktopBrowserMediaPort = 8444;
        public string DesktopBrowserCertificatePath = "";
        public bool DesktopBrowserAutomaticCertificate;
        public bool DesktopBrowserCertificateAgreementAccepted;
        public bool VirtualCamera = true;   // feed the decoded picture to the NX Remote Play Camera (only does anything once the camera is installed)

        public string ScaleHintForSDL => RendererScale switch
        {
            SDLScaleMode.Linear => "linear",
            SDLScaleMode.Nearest => "nearest",
            SDLScaleMode.Best => "best",
            _ => throw new NotImplementedException(),
        };

        public string GetFilePathForVideo()
        {
            var format = $"NxRemotePlay_{DateTime.Now:yyyy_MM_dd_HH_mm_ss}.mp4";
            return Path.Combine(RecordingsPath, format);
        }

        public string GetFilePathForScreenshot()
        {
            var format = $"NxRemotePlay_{DateTime.Now:yyyy_MM_dd_HH_mm_ss}.png";
            return Path.Combine(ScreenshotsPath, format);
        }



        static string DefaultPlatformVideoPath()
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        }

        static string DefaultPlatformPicturePath()
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        }

        public string SerializeToJson()
        {
            return JsonSerializer.Serialize(this, OptionsJsonSerializer.Default.NxRemotePlayOptions);
        }

        public static Options FromJson(string json)
        {
            try
            {
                return JsonSerializer.Deserialize<Options>(json, OptionsJsonSerializer.Default.NxRemotePlayOptions)!;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed to deserialize options from json: " + ex);
                return new Options();
            }
        }
    }

    // When using AOT we must use source generation for json serialization since reflection is not available
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        IncludeFields = true,
        IgnoreReadOnlyProperties = true)]
    [JsonSerializable(typeof(Options), TypeInfoPropertyName = "NxRemotePlayOptions")]
    internal partial class OptionsJsonSerializer : JsonSerializerContext
    {
    }
}
