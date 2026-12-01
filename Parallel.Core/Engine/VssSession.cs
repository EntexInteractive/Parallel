// Copyright 2026 Entex Interactive

using System.Management;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Parallel.Core.Engine
{
    /// <summary>
    /// Volume Shadow Copies for the volumes being backed up, so files that are open or locked can still be read consistently.
    /// The shadow copies are deleted on dispose.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class VssSession : IDisposable
    {
        private readonly Dictionary<string, (string Device, ManagementObject Shadow)> _volumes = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsElevated()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>
        /// Creates shadow copies of the volumes holding <paramref name="paths"/>. Volumes that cannot be shadowed are read live (reported through <paramref name="progress"/>).
        /// Returns null when shadow copies are unavailable (not elevated).
        /// </summary>
        public static VssSession? TryCreate(IEnumerable<string> paths, IEngineProgress progress)
        {
            if (!IsElevated())
            {
                progress.Message("Not running as administrator: backing up live files without a shadow copy. Locked files will be reported as errors.");
                return null;
            }

            VssSession session = new();
            foreach (string volume in paths.Select(Path.GetPathRoot).Where(r => !string.IsNullOrEmpty(r)).Select(r => r!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (volume.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(volume).DriveType != DriveType.Fixed)
                {
                    progress.Message($"No shadow copy for {volume} (not a local fixed drive); reading live files.");
                    continue;
                }

                try
                {
                    session._volumes[volume] = CreateShadow(volume);
                    progress.Message($"Created shadow copy of {volume}");
                }
                catch (Exception ex) when (ex is ManagementException or InvalidOperationException or UnauthorizedAccessException)
                {
                    progress.Message($"Could not create a shadow copy of {volume} ({ex.Message}); reading live files.");
                }
            }

            return session;
        }

        private static (string, ManagementObject) CreateShadow(string volume)
        {
            using ManagementClass shadowClass = new(new ManagementPath(@"\\.\root\cimv2:Win32_ShadowCopy"));
            using ManagementBaseObject input = shadowClass.GetMethodParameters("Create");
            input["Volume"] = volume.EndsWith('\\') ? volume : volume + "\\";
            input["Context"] = "ClientAccessible";

            using ManagementBaseObject output = shadowClass.InvokeMethod("Create", input, null);
            uint code = Convert.ToUInt32(output["ReturnValue"]);
            if (code != 0) throw new InvalidOperationException($"Win32_ShadowCopy.Create returned {code}");

            string id = (string)output["ShadowID"];
            using ManagementObjectSearcher searcher = new(@"root\cimv2", $"SELECT * FROM Win32_ShadowCopy WHERE ID = '{id.Replace("'", string.Empty)}'");
            foreach (ManagementObject shadow in searcher.Get().Cast<ManagementObject>())
            {
                return ((string)shadow["DeviceObject"], shadow);
            }

            throw new InvalidOperationException($"Shadow copy {id} was created but cannot be found.");
        }

        /// <summary>Maps a live path to the same path inside the shadow copy, if its volume has one.</summary>
        public string Map(string path)
        {
            string? root = Path.GetPathRoot(path);
            if (root == null || !_volumes.TryGetValue(root, out (string Device, ManagementObject) shadow)) return path;
            return shadow.Device.TrimEnd('\\') + "\\" + path[root.Length..];
        }

        public void Dispose()
        {
            foreach ((string volume, (_, ManagementObject shadow)) in _volumes)
            {
                try
                {
                    shadow.Delete();
                }
                catch (ManagementException ex)
                {
                    Log.Warning("Could not delete the shadow copy of {Volume}: {Error}", volume, ex.Message);
                }
                finally
                {
                    shadow.Dispose();
                }
            }

            _volumes.Clear();
        }
    }
}
