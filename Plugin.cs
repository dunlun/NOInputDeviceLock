using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Rewired;
using UnityEngine;

namespace InputDeviceLock
{
    /// <summary>
    /// Makes the Control Mapper's "Remove Controller" button permanent for Nuclear Option 0.35.
    ///
    /// The game's Rewired Input Manager auto-assigns every connected joystick on launch, so a device removed in the
    /// Controls screen comes back after a restart. This plugin:
    ///  1. remembers every device removed through the "Remove Controller" button (OnRemoveCurrentController) in a
    ///     persistent list (BepInEx\config\local.nuclearoption.inputdevicelock.removed.txt), keyed by the device's
    ///     GUID/name/hardware name;
    ///  2. hooks the single internal Rewired method that ALL joystick assignment paths funnel through
    ///     (Player.ControllerHelper.qnSsAHYbOMZDuhUMLmYeeehMmfMk(Joystick, bool)) and rejects remembered devices —
    ///     auto-assignment at start, the Control Mapper "Assign Controller" button and the saved-assignment loader
    ///     are all covered; a periodic sweep also unassigns them as a fallback;
    ///  3. unblocks a device automatically when the player assigns it again through "Assign Controller"
    ///     (AssignController(Player, int)), so nothing is ever permanently lost.
    /// Optional manual filters (BlockedDevices / AllowedDevices with Mode Blacklist|Whitelist) still work on top.
    /// </summary>
    [BepInPlugin(Guid, "Input Device Lock", Version)]
    public sealed class InputDeviceLockPlugin : BaseUnityPlugin
    {
        public const string Guid = "local.nuclearoption.inputdevicelock";
        public const string Version = "1.1.0";

        private ConfigEntry<bool> _enabled;
        private ConfigEntry<bool> _logDevices;
        private ConfigEntry<bool> _autoPersist;
        private ConfigEntry<bool> _clearRemovedList;
        private ConfigEntry<string> _mode;
        private ConfigEntry<string> _blocked;
        private ConfigEntry<string> _allowed;

        private static InputDeviceLockPlugin _instance;

        private readonly List<string> _blockTokens = new List<string>();
        private readonly List<string> _allowTokens = new List<string>();
        private readonly List<RemovedDevice> _removed = new List<RemovedDevice>();
        private readonly HashSet<int> _loggedIds = new HashSet<int>();
        private readonly HashSet<string> _blockedLogged = new HashSet<string>();
        private Harmony _harmony;
        private float _nextTick;
        private float _nextError;

        private sealed class RemovedDevice
        {
            public string Guid;
            public string Name;
            public string HardwareName;
            public string HardwareIdentifier;
        }

        private void Awake()
        {
            _instance = this;
            _enabled = Config.Bind("General", "Enabled", true,
                "Master switch for the device lock.");
            _logDevices = Config.Bind("General", "LogDevices", true,
                "Write all detected joysticks (name, hardwareName, hardwareIdentifier, GUID) to BepInEx\\LogOutput.log.");
            _autoPersist = Config.Bind("General", "AutoPersistRemovals", true,
                "Remember devices removed with the Remove Controller button in the Controls screen and keep them " +
                "removed after every restart.");
            _clearRemovedList = Config.Bind("General", "ClearRemovedListOnStart", false,
                "Set to true to forget ALL remembered removals on the next start (the value resets itself).");
            _mode = Config.Bind("Filter", "Mode", "Blacklist",
                "Manual extra filter. Blacklist: block joysticks matching BlockedDevices. Whitelist: block every " +
                "joystick except those matching AllowedDevices (empty AllowedDevices in Whitelist mode blocks all).");
            _blocked = Config.Bind("Filter", "BlockedDevices", "",
                "Manual extra list: comma / semicolon separated, case-insensitive substrings matched against a " +
                "joystick's name, hardwareName, hardwareIdentifier and device GUID. Example: vJoy, XInput, TrackIR");
            _allowed = Config.Bind("Filter", "AllowedDevices", "",
                "Used in Whitelist mode: comma / semicolon separated substrings of joysticks to ALLOW.");
            ReloadTokens();
            LoadRemovedList();
            if (_clearRemovedList.Value)
            {
                _removed.Clear();
                DeleteRemovedFile();
                _clearRemovedList.Value = false;
                Config.Save();
                Logger.LogInfo("Input Device Lock: removed-device list cleared on request.");
            }
            InstallHooks();
            Logger.LogInfo("Input Device Lock " + Version + " loaded (" + _removed.Count + " remembered device(s)).");
        }

        private string RemovedFilePath => Path.Combine(Paths.ConfigPath, Guid + ".removed.txt");

        private void ReloadTokens()
        {
            _blockTokens.Clear();
            _allowTokens.Clear();
            _blockTokens.AddRange(ParseList(_blocked.Value));
            _allowTokens.AddRange(ParseList(_allowed.Value));
        }

        private static IEnumerable<string> ParseList(string value)
        {
            if (string.IsNullOrEmpty(value)) yield break;
            string[] parts = value.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string t = parts[i].Trim();
                if (t.Length > 0) yield return t;
            }
        }

        // ---- persistent removed list ---------------------------------------------------------------

        private void LoadRemovedList()
        {
            try
            {
                string path = RemovedFilePath;
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    RemovedDevice d = ParseLine(lines[i]);
                    if (d != null) _removed.Add(d);
                }
                if (_removed.Count > 0)
                    Logger.LogInfo("Input Device Lock: loaded " + _removed.Count + " remembered device(s) from " + path);
            }
            catch (Exception e)
            {
                Logger.LogError("Input Device Lock: failed to load removed list: " + e);
            }
        }

        private static RemovedDevice ParseLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string[] p = line.Split('|');
            if (p.Length < 3) return null;
            RemovedDevice d = new RemovedDevice();
            d.Guid = p[0].Trim();
            d.Name = p[1].Trim();
            d.HardwareName = p[2].Trim();
            d.HardwareIdentifier = p.Length > 3 ? p[3].Trim() : "";
            return d;
        }

        private void SaveRemovedList()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < _removed.Count; i++)
                {
                    RemovedDevice d = _removed[i];
                    sb.Append(d.Guid).Append('|').Append(d.Name).Append('|').Append(d.HardwareName).Append('|').Append(d.HardwareIdentifier).AppendLine();
                }
                File.WriteAllText(RemovedFilePath, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception e)
            {
                Logger.LogError("Input Device Lock: failed to save removed list: " + e);
            }
        }

        private void DeleteRemovedFile()
        {
            try
            {
                string path = RemovedFilePath;
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception e)
            {
                Logger.LogError("Input Device Lock: failed to delete removed list: " + e);
            }
        }

        private void RememberRemoved(Joystick j)
        {
            if (j == null) return;
            string guid = Safe(delegate { return j.deviceInstanceGuid.ToString(); });
            string name = Safe(delegate { return j.name; });
            string hw = Safe(delegate { return j.hardwareName; });
            string hi = Safe(delegate { return j.hardwareIdentifier; });
            for (int i = 0; i < _removed.Count; i++)
            {
                RemovedDevice d = _removed[i];
                if (SameDevice(d, guid, name, hw)) return; // already remembered
            }
            RemovedDevice nd = new RemovedDevice { Guid = guid, Name = name, HardwareName = hw, HardwareIdentifier = hi };
            _removed.Add(nd);
            SaveRemovedList();
            Logger.LogInfo("Input Device Lock: remembered removed joystick '" + name + "' (guid=" + guid + "). It will not come back after restart.");
        }

        private void ForgetRemoved(Joystick j)
        {
            if (j == null) return;
            string guid = Safe(delegate { return j.deviceInstanceGuid.ToString(); });
            string name = Safe(delegate { return j.name; });
            string hw = Safe(delegate { return j.hardwareName; });
            bool changed = false;
            for (int i = _removed.Count - 1; i >= 0; i--)
            {
                if (SameDevice(_removed[i], guid, name, hw))
                {
                    _removed.RemoveAt(i);
                    changed = true;
                }
            }
            if (changed)
            {
                SaveRemovedList();
                Logger.LogInfo("Input Device Lock: unblocked joystick '" + name + "' because it was assigned again in the Controls screen.");
            }
        }

        private static bool SameDevice(RemovedDevice d, string guid, string name, string hw)
        {
            if (d.Guid.Length > 0 && guid.Length > 0)
            {
                return string.Equals(NormalizeGuid(d.Guid), NormalizeGuid(guid), StringComparison.OrdinalIgnoreCase);
            }
            return string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(d.HardwareName, hw, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeGuid(string g)
        {
            return (g ?? "").Trim().Trim('{', '}').ToLowerInvariant();
        }

        // ---- Rewired hooks --------------------------------------------------------------------------

        private void InstallHooks()
        {
            try
            {
                // 1. The choke point of every joystick assignment (auto-assign, Control Mapper, saved data loader).
                Type chType = typeof(Player).GetNestedType("ControllerHelper", BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo target = null;
                if (chType != null)
                {
                    MethodInfo[] methods = chType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo m = methods[i];
                        if (m.Name != "qnSsAHYbOMZDuhUMLmYeeehMmfMk") continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length == 2 && ps[0].ParameterType == typeof(Joystick) && ps[1].ParameterType == typeof(bool))
                        {
                            target = m;
                            break;
                        }
                    }
                }
                _harmony = new Harmony(Guid);
                if (target != null)
                {
                    MethodInfo prefix = typeof(InputDeviceLockPlugin).GetMethod(nameof(AssignPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                    Logger.LogInfo("Input Device Lock: Rewired joystick assignment hook installed (" + target.Name + "(Joystick, bool)).");
                }
                else
                {
                    Logger.LogWarning("Input Device Lock: Rewired joystick assignment method not found; using periodic cleanup only.");
                }

                // 2. The Controls screen "Remove Controller" button -> remember the device.
                Type cmType = typeof(Rewired.UI.ControlMapper.ControlMapper);
                MethodInfo onRemove = AccessTools.Method(cmType, "OnRemoveCurrentController");
                if (onRemove != null)
                {
                    MethodInfo rp = typeof(InputDeviceLockPlugin).GetMethod(nameof(OnRemoveCurrentControllerPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(onRemove, prefix: new HarmonyMethod(rp));
                    Logger.LogInfo("Input Device Lock: Remove Controller button hook installed.");
                }
                else
                {
                    Logger.LogWarning("Input Device Lock: ControlMapper.OnRemoveCurrentController not found; removals will not be remembered.");
                }

                // 3. Assign Controller -> forget the device (explicit re-add overrides the lock).
                MethodInfo onAssign = AccessTools.Method(cmType, "AssignController", new[] { typeof(Player), typeof(int) });
                if (onAssign != null)
                {
                    MethodInfo ap = typeof(InputDeviceLockPlugin).GetMethod(nameof(AssignControllerPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(onAssign, prefix: new HarmonyMethod(ap));
                    Logger.LogInfo("Input Device Lock: Assign Controller hook installed.");
                }
                else
                {
                    Logger.LogWarning("Input Device Lock: ControlMapper.AssignController not found.");
                }
            }
            catch (Exception e)
            {
                Logger.LogError("Input Device Lock: hook install failed: " + e);
            }
        }

        private static bool AssignPrefix(Joystick __0)
        {
            try
            {
                InputDeviceLockPlugin p = _instance;
                if (p == null || !p._enabled.Value) return true;
                if (__0 != null && p.IsBlocked(__0))
                {
                    p.LogBlocked(__0, "assignment blocked");
                    return false;
                }
            }
            catch (Exception e)
            {
                InputDeviceLockPlugin p = _instance;
                if (p != null) p.LogErrorThrottled(e);
            }
            return true;
        }

        private static void OnRemoveCurrentControllerPrefix(object __instance)
        {
            try
            {
                InputDeviceLockPlugin p = _instance;
                if (p == null || !p._enabled.Value || !p._autoPersist.Value) return;
                FieldInfo fid = AccessTools.Field(__instance.GetType(), "currentJoystickId");
                if (fid == null) return;
                object v = fid.GetValue(__instance);
                int id = v == null ? -1 : Convert.ToInt32(v);
                if (id < 0) return;
                Joystick j = ReInput.controllers.GetJoystick(id);
                if (j == null) return;
                p.RememberRemoved(j);
            }
            catch (Exception e)
            {
                InputDeviceLockPlugin p = _instance;
                if (p != null) p.LogErrorThrottled(e);
            }
        }

        private static void AssignControllerPrefix(object __instance, Player __0, int __1)
        {
            try
            {
                InputDeviceLockPlugin p = _instance;
                if (p == null || !p._enabled.Value) return;
                Joystick j = ReInput.controllers.GetJoystick(__1);
                if (j == null) return;
                p.ForgetRemoved(j);
            }
            catch (Exception e)
            {
                InputDeviceLockPlugin p = _instance;
                if (p != null) p.LogErrorThrottled(e);
            }
        }

        // ---- periodic sweep --------------------------------------------------------------------------

        private void Update()
        {
            if (!_enabled.Value) return;
            if (Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + 0.25f;
            try
            {
                if (!ReInput.isReady) return;
                ScanAndLogDevices();
                EnforceAssignments();
            }
            catch (Exception e)
            {
                LogErrorThrottled(e);
            }
        }

        private void ScanAndLogDevices()
        {
            IList<Joystick> joysticks = ReInput.controllers.Joysticks;
            if (joysticks == null) return;
            for (int i = 0; i < joysticks.Count; i++)
            {
                Joystick j = joysticks[i];
                if (j == null) continue;
                int id;
                try { id = j.id; }
                catch { continue; }
                if (_loggedIds.Contains(id)) continue;
                _loggedIds.Add(id);
                try
                {
                    Logger.LogInfo(string.Format(
                        "device id={0} blocked={1} name='{2}' hardwareName='{3}' hardwareIdentifier='{4}' guid={5} type={6} assigned={7}",
                        id, IsBlocked(j), Safe(delegate { return j.name; }), Safe(delegate { return j.hardwareName; }),
                        Safe(delegate { return j.hardwareIdentifier; }), Safe(delegate { return j.deviceInstanceGuid.ToString(); }),
                        Safe(delegate { return j.type.ToString(); }), ReInput.controllers.IsJoystickAssigned(j)));
                }
                catch (Exception e)
                {
                    LogErrorThrottled(e);
                }
            }
        }

        private void EnforceAssignments()
        {
            IList<Joystick> joysticks = ReInput.controllers.Joysticks;
            if (joysticks == null) return;
            for (int i = 0; i < joysticks.Count; i++)
            {
                Joystick j = joysticks[i];
                if (j == null) continue;
                if (!IsBlocked(j)) continue;
                bool assigned;
                try { assigned = ReInput.controllers.IsJoystickAssigned(j); }
                catch { continue; }
                if (!assigned) continue;
                LogBlocked(j, "removed from players");
                try
                {
                    ReInput.controllers.RemoveJoystickFromAllPlayers(j, true);
                }
                catch (Exception e)
                {
                    LogErrorThrottled(e);
                }
            }
        }

        // ---- matching --------------------------------------------------------------------------------

        private bool IsBlocked(Joystick j)
        {
            if (j == null) return false;
            if (_autoPersist.Value && IsRemoved(j)) return true;
            string mode = (_mode.Value ?? "Blacklist").Trim();
            if (mode.Equals("Whitelist", StringComparison.OrdinalIgnoreCase))
            {
                if (_allowTokens.Count == 0) return true;
                for (int i = 0; i < _allowTokens.Count; i++)
                {
                    if (Matches(j, _allowTokens[i])) return false;
                }
                return true;
            }
            for (int i = 0; i < _blockTokens.Count; i++)
            {
                if (Matches(j, _blockTokens[i])) return true;
            }
            return false;
        }

        private bool IsRemoved(Joystick j)
        {
            string guid = Safe(delegate { return j.deviceInstanceGuid.ToString(); });
            string name = Safe(delegate { return j.name; });
            string hw = Safe(delegate { return j.hardwareName; });
            for (int i = 0; i < _removed.Count; i++)
            {
                if (SameDevice(_removed[i], guid, name, hw)) return true;
            }
            return false;
        }

        private static bool Matches(Joystick j, string token)
        {
            string t = (token ?? "").Trim();
            if (t.Length == 0) return false;
            string[] fields = new string[]
            {
                Safe(delegate { return j.name; }),
                Safe(delegate { return j.hardwareName; }),
                Safe(delegate { return j.hardwareIdentifier; }),
                Safe(delegate { return j.deviceInstanceGuid.ToString(); }),
                Safe(delegate { return j.tag; })
            };
            if (t.StartsWith("guid:", StringComparison.OrdinalIgnoreCase))
            {
                return fields[3].IndexOf(t.Substring(5).Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
            }
            if (t.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            {
                string want = t.Substring(3).Trim();
                return Safe(delegate { return j.id.ToString(); }).Equals(want, StringComparison.OrdinalIgnoreCase);
            }
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private void LogBlocked(Joystick j, string what)
        {
            string key;
            try { key = j.id + "|" + what; }
            catch { return; }
            if (!_blockedLogged.Add(key)) return;
            try
            {
                Logger.LogInfo(string.Format(
                    "blocked joystick id={0} ({1}): name='{2}' hardwareName='{3}' hardwareIdentifier='{4}' guid={5}",
                    j.id, what, Safe(delegate { return j.name; }), Safe(delegate { return j.hardwareName; }),
                    Safe(delegate { return j.hardwareIdentifier; }), Safe(delegate { return j.deviceInstanceGuid.ToString(); })));
            }
            catch { }
        }

        private static string Safe(Func<string> f)
        {
            try { return f() ?? ""; }
            catch { return ""; }
        }

        private void LogErrorThrottled(Exception e)
        {
            if (Time.unscaledTime < _nextError) return;
            _nextError = Time.unscaledTime + 10f;
            Logger.LogError("Input Device Lock: " + e);
        }
    }
}
