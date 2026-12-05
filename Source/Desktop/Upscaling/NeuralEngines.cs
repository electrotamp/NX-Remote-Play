using Microsoft.ML.OnnxRuntime;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace NxRemotePlay.Client.Upscaling
{
    // What runs the neural networks. DirectML ships with the app and works on any DirectX 12 card. NVIDIA's TensorRT for RTX
    // (RTX 30 series and newer) is faster on those cards; it is NVIDIA software under NVIDIA's licence, so the app does not carry it:
    // it is used when its files are present in %LOCALAPPDATA%\NX-Remote-Play\Engines\tensorrt-rtx-* (the DLLs of NVIDIA's
    // onnxruntime-ep-nv-tensorrt-rtx package), and loaded into ONNX Runtime as a plug-in. The upscale panel can fetch that package
    // from PyPI when the user asks (StartInstall), checked against its published SHA-256.
    public enum NeuralEngine { Auto, DirectML, TensorRtRtx }

    internal static class NeuralEngines
    {
        const string TensorRtEpName = "NvTensorRTRTXExecutionProvider", RegistrationName = "nv_tensorrt_rtx";
        static readonly object gate = new();
        static bool tried;
        static OrtEpDevice? tensorRtDevice;
        static string tensorRtNote = "";
        static Task? install;

        // NVIDIA's package: the plug-in is Apache-2.0, the TensorRT for RTX runtime inside it is under NVIDIA's licence (LicenceUrl)
        const string PackageUrl = "https://files.pythonhosted.org/packages/4a/78/0e0f3645109e1407d3a9e0b947ae4df6cc086aef34e47ca578275d80e2fe/onnxruntime_ep_nv_tensorrt_rtx_cu12-0.5.0-py3-none-win_amd64.whl";
        const string PackageSha256 = "bcf6da6490f5c0796ae02165732edd919c1ff8f7d7648b14a4a76385cbf6d7e8", PackageFolder = "tensorrt-rtx-0.5.0-cu12";
        public const string LicenceUrl = "https://docs.nvidia.com/deeplearning/tensorrt-rtx/latest/reference/sla.html";
        public const string DownloadSize = "115 MB";
        public static volatile string InstallStatus = "";
        public static bool Installing => install is { IsCompleted: false };

        public static string EnginesFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NX-Remote-Play", "Engines");

        public static string Label(NeuralEngine engine) => engine switch
        {
            NeuralEngine.DirectML => "DirectML",
            NeuralEngine.TensorRtRtx => "NVIDIA TensorRT",
            _ => "Auto",
        };

        // Null when TensorRT for RTX can run here, otherwise why not.
        public static string? WhyNoTensorRt()
        {
            Load();
            return tensorRtDevice is null ? tensorRtNote : null;
        }

        // TensorRT's memory on the card (CUDA), for tensors that stay there (NeuralRunnerOnCard); null when TensorRT cannot run.
        public static OrtMemoryInfo? TensorRtMemory()
        {
            Load();
            return tensorRtDevice?.GetMemoryInfo(OrtDeviceMemoryType.DEFAULT);
        }

        // The engine a runner uses for this choice: Auto takes TensorRT when it can run.
        public static NeuralEngine Resolve(NeuralEngine wanted) =>
            wanted == NeuralEngine.DirectML ? NeuralEngine.DirectML :
            WhyNoTensorRt() is null ? NeuralEngine.TensorRtRtx : NeuralEngine.DirectML;

        // Adds TensorRT for RTX to the session; the compiled kernels are kept in Engines\cache so later starts are quick.
        public static void AppendTensorRt(SessionOptions options)
        {
            Load();
            var device = tensorRtDevice ?? throw new Exception(tensorRtNote);
            var cache = Path.Combine(EnginesFolder, "cache");
            Directory.CreateDirectory(cache);
            options.AppendExecutionProvider(OrtEnv.Instance(), new[] { device }, new Dictionary<string, string> { ["nv_runtime_cache_path"] = cache });
        }

        // Fetches and unpacks NVIDIA's package in the background; the panel shows InstallStatus.
        public static void StartInstall()
        {
            lock (gate)
            {
                if (Installing) return;
                InstallStatus = "starting";
                install = Task.Run(Install);
            }
        }

        static async Task Install()
        {
            var download = Path.Combine(EnginesFolder, "tensorrt-rtx.download");
            try
            {
                Directory.CreateDirectory(EnginesFolder);
                using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) })
                using (var response = await http.GetAsync(PackageUrl, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();
                    long total = response.Content.Headers.ContentLength ?? 0, done = 0;
                    await using var source = await response.Content.ReadAsStreamAsync();
                    await using var file = File.Create(download);
                    var buffer = new byte[1 << 20];
                    for (int n; (n = await source.ReadAsync(buffer)) > 0;)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, n));
                        done += n;
                        InstallStatus = total > 0 ? $"downloading {done * 100 / total}%" : $"downloading {done >> 20} MB";
                    }
                }
                InstallStatus = "checking the download";
                string hash;
                await using (var file = File.OpenRead(download)) hash = Convert.ToHexString(await SHA256.HashDataAsync(file));
                if (!hash.Equals(PackageSha256, StringComparison.OrdinalIgnoreCase)) throw new Exception("the download does not match NVIDIA's published package");
                var target = Path.Combine(EnginesFolder, PackageFolder);
                var staging = target + ".part";
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
                using (var zip = ZipFile.OpenRead(download))
                    foreach (var entry in zip.Entries)
                        if (entry.FullName.StartsWith("onnxruntime_ep_nv_tensorrt_rtx/", StringComparison.Ordinal) && (entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                            entry.ExtractToFile(Path.Combine(staging, entry.Name), true);
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(staging, target);
                lock (gate) if (tensorRtDevice is null) tried = false;   // looked for again on next use
                InstallStatus = "installed";
            }
            catch (Exception ex)
            {
                InstallStatus = "failed: " + ex.Message;
                Program.LogError("upscaler", "TensorRT for RTX download failed: " + ex);
            }
            finally
            {
                try { File.Delete(download); } catch (Exception) { }
            }
        }

        static void Load()
        {
            lock (gate)
            {
                if (tried) return;
                tried = true;
                try
                {
                    var folder = Directory.Exists(EnginesFolder)
                        ? Directory.GetDirectories(EnginesFolder, "tensorrt-rtx-*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase).FirstOrDefault(d => File.Exists(Path.Combine(d, "onnxruntime_providers_nv_tensorrt_rtx.dll")))
                        : null;
                    if (folder is null) { tensorRtNote = "not installed"; return; }
                    // the plug-in loads TensorRT's own DLLs from its folder
                    Environment.SetEnvironmentVariable("PATH", folder + ";" + Environment.GetEnvironmentVariable("PATH"));
                    var env = OrtEnv.Instance();
                    env.RegisterExecutionProviderLibrary(RegistrationName, Path.Combine(folder, "onnxruntime_providers_nv_tensorrt_rtx.dll"));
                    var devices = env.GetEpDevices();
                    // the device carries the documented provider name or the name it was registered under, depending on the plug-in version
                    tensorRtDevice = devices.FirstOrDefault(d => (string.Equals(d.EpName, TensorRtEpName, StringComparison.OrdinalIgnoreCase) || d.EpName == RegistrationName) && d.HardwareDevice.Type == OrtHardwareDeviceType.GPU);
                    tensorRtNote = tensorRtDevice is null ? "no RTX 30 series or newer card found" : "";
                    Program.LogError("upscaler", "TensorRT for RTX from " + folder + ": " + (tensorRtDevice is null ? tensorRtNote : "ready") +
                        "; devices: " + string.Join(", ", devices.Select(d => d.EpName + " on " + d.HardwareDevice.Vendor + " " + d.HardwareDevice.Type)));
                }
                catch (Exception ex)
                {
                    tensorRtNote = "could not load (" + ex.Message + ")";
                    Program.LogError("upscaler", "TensorRT for RTX could not load: " + ex);
                }
            }
        }
    }
}
