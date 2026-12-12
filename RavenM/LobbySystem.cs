using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Steamworks;
using HarmonyLib;
using System;
using System.Diagnostics;
using System.Linq;
using RavenM.RSPatch.Wrapper;
using System.Text.RegularExpressions;
using Ravenfield.Mutator.Configuration;
using SimpleJSON;
using System.Globalization;
using Ravenfield.Trigger;

namespace RavenM
{
    [HarmonyPatch(typeof(ModManager), nameof(ModManager.OnGameManagerStart))]
    public class CleanupListPatch
    {
        static void Prefix(ModManager __instance)
        {
            if (__instance.noContentMods)
                __instance.noWorkshopMods = true;
        }
    }
    
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.StartLevel))]
    public class OnStartPatch
    {
        static bool Prefix()
        {
            if (LobbySystem.instance.InLobby && !LobbySystem.instance.IsLobbyOwner && !LobbySystem.instance.ReadyToPlay)
                return false;
            OptionsPatch.SetConfigValues(false);

            // Only start if all members are ready.
            if (LobbySystem.instance.LobbyDataReady && LobbySystem.instance.IsLobbyOwner)
            {
                foreach (var memberId in LobbySystem.instance.GetLobbyMembers())
                {
                    if (LobbySystem.instance.GetMemberDataValue(memberId, "loaded") != "yes")
                    {
                        if (!LobbySystem.instance.HasCommittedToStart) {
                            LobbySystem.instance.IntentionToStart = true;
                            return false;
                        }
                    }
                }
                LobbySystem.instance.HasCommittedToStart = false;
            }

            if (LobbySystem.instance.IsLobbyOwner)
            {
                IngameNetManager.instance.OpenRelay();

                LobbySystem.instance.SetLobbyDataDedup("started", "yes");
            }

            LobbySystem.instance.ReadyToPlay = false;
            return true;
        }
    }

    [HarmonyPatch(typeof(LoadoutUi), nameof(LoadoutUi.OnDeployClick))]
    public class FirstDeployPatch
    {
        static bool Prefix()
        {
            if (LobbySystem.instance.InLobby)
            {
                // Ignore players who joined mid-game.
                if ((bool)typeof(LoadoutUi).GetField("hasAcceptedLoadoutOnce", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(LoadoutUi.instance))
                    return true;

                // Wait for everyone to load in first.
                foreach (var memberId in LobbySystem.instance.GetLobbyMembers())
                {
                    if (LobbySystem.instance.GetMemberDataValue(memberId, "ready") != "yes")
                    {
                        // Ignore players that just joined and are loading mods.
                        if (LobbySystem.instance.GetMemberDataValue(memberId, "loaded") != "yes")
                            continue;

                        return false;
                    }
                }
            }
            if (IngameNetManager.instance.IsHost || LobbySystem.instance.IsLobbyOwner)
            {
                Plugin.logger.LogInfo("SendNetworkGameObjectsHashesPacket()");
                WLobby.SendNetworkGameObjectsHashesPacket();
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameManager), "StartGame")]
    public class FinalizeStartPatch
    {
        // Maps sometimes have their own vehicles. We need to tag them.
        static void Prefix()
        {
            if (!LobbySystem.instance.InLobby)
                return;

            // The game will destroy any vehicles that have already spawned. Ignore them.
            var ignore = UnityEngine.Object.FindObjectsOfType<Vehicle>();
            Plugin.logger.LogInfo($"Ignore list: {ignore.Length}");

            var map = GameManager.instance.lastMapEntry;
            string mapName = map != null && !string.IsNullOrEmpty(map.metaData.displayName) ? map.metaData.displayName : (map?.sceneName ?? "Official");
            ulong mapHash = (ulong)mapName.GetHashCode();

            foreach (var vehicle in Resources.FindObjectsOfTypeAll<Vehicle>())
            {
                if (!vehicle.TryGetComponent(out PrefabTag _) && !Array.Exists(ignore, x => x == vehicle))
                {
                    Plugin.logger.LogInfo($"Detected map vehicle with name: {vehicle.name}, and from map: {mapName}.");

                    var tag = vehicle.gameObject.AddComponent<PrefabTag>();
                    tag.NameHash = vehicle.name.GetHashCode();
                    tag.Mod = mapHash;
                    IngameNetManager.PrefabCache[new Tuple<int, ulong>(tag.NameHash, tag.Mod)] = vehicle.gameObject;
                }
            }

            foreach (var projectile in Resources.FindObjectsOfTypeAll<Projectile>())
            {
                if (!projectile.TryGetComponent(out PrefabTag _))
                {
                    Plugin.logger.LogInfo($"Detected map projectile with name: {projectile.name}, and from map: {mapName}.");

                    var tag = projectile.gameObject.AddComponent<PrefabTag>();
                    tag.NameHash = projectile.name.GetHashCode();
                    tag.Mod = mapHash;
                    IngameNetManager.PrefabCache[new Tuple<int, ulong>(tag.NameHash, tag.Mod)] = projectile.gameObject;
                }
            }

            foreach (var destructible in Resources.FindObjectsOfTypeAll<Destructible>())
            {
                var prefab = DestructiblePacket.Root(destructible);

                if (!prefab.TryGetComponent(out PrefabTag _))
                {
                    Plugin.logger.LogInfo($"Detected map destructible with name: {prefab.name}, and from map: {mapName}.");

                    IngameNetManager.TagPrefab(prefab, mapHash);
                }
            }

            foreach (var destructible in UnityEngine.Object.FindObjectsOfType<Destructible>())
            {
                // One shot created destructibles -- not cool!
                var root = DestructiblePacket.Root(destructible);

                if (IngameNetManager.instance.ClientDestructibles.ContainsValue(root))
                    continue;

                // FIXME: Shitty hack. The assumption is map destructibles are consistent
                // and thus will always spawn in the same positions regardless of the
                // client run. I have no idea how correct this assumption actually is.
                int id = root.transform.position.GetHashCode() ^ root.name.GetHashCode();

                if (root.TryGetComponent(out GuidComponent guid))
                    id = guid.guid;
                else
                    root.AddComponent<GuidComponent>().guid = id;

                IngameNetManager.instance.ClientDestructibles[id] = root;

                Plugin.logger.LogInfo($"Registered new destructible root with name: {root.name} and id: {id}");
            }

            IngameNetManager.instance.MapWeapons.Clear();
            foreach (var triggerEquipWeapon in Resources.FindObjectsOfTypeAll<TriggerEquipWeapon>())
            {
                if (triggerEquipWeapon.weaponType == TriggerEquipWeapon.WeaponType.FromWeaponEntry
                    && triggerEquipWeapon.weaponEntry != null
                    && !WeaponManager.instance.allWeapons.Contains(triggerEquipWeapon.weaponEntry))
                {
                    var entry = triggerEquipWeapon.weaponEntry;
                    Plugin.logger.LogInfo($"Detected map weapon with name: {entry.name}, and from map: {mapName}.");
                    IngameNetManager.instance.MapWeapons.Add(entry);
                }
            }
        }

        static void Postfix()
        {
            if (!LobbySystem.instance.LobbyDataReady)
                return;

            if (LobbySystem.instance.IsLobbyOwner)
                IngameNetManager.instance.StartAsServer();
            else
                IngameNetManager.instance.StartAsClient(LobbySystem.instance.OwnerID); 

            LobbySystem.instance.SetMemberDataDirect("ready", "yes");
        }
    }

    [HarmonyPatch(typeof(MainMenu), nameof(MainMenu.GoBack))]
    public class GoBackPatch
    {
        static bool Prefix()
        {
            if (LobbySystem.instance.InLobby && (int)typeof(MainMenu).GetField("page", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(MainMenu.instance) == MainMenu.PAGE_INSTANT_ACTION)
                return false;

            return true;
        }
    }

    [HarmonyPatch(typeof(ModManager), nameof(ModManager.FinalizeLoadedModContent))]
    public class AfterModsLoadedPatch
    {
        static void Postfix()
        {
            ModManager.instance.actorSkins.Sort((x, y) => x.name.CompareTo(y.name));
            ModManager.instance.ContentChanged();

            // Sort vehicles
            var moddedVehicles = ModManager.AllVehiclePrefabs().ToList();
            moddedVehicles.Sort((x, y) => x.name.CompareTo(y.name));
            LobbySystem.instance.sortedModdedVehicles = moddedVehicles;

            // Sort mutators
            ModManager.instance.loadedMutators.Sort((x, y) => x.name.CompareTo(y.name));

            if (!LobbySystem.instance.InLobby || !LobbySystem.instance.LobbyDataReady || LobbySystem.instance.IsLobbyOwner || LobbySystem.instance.ModsToDownload.Count > 0)
                return;

            LobbySystem.instance.SetMemberDataDirect("loaded", "yes");
        }
    }

    [HarmonyPatch(typeof(SteamMatchmaking), nameof(SteamMatchmaking.LeaveLobby))]
    public class OnLobbyLeavePatch
    {
        static void Postfix()
        {
            LobbySystem.instance.InLobby = false;
            LobbySystem.instance.ReadyToPlay = true;
            LobbySystem.instance.LobbyDataReady = false;
            if (LobbySystem.instance.LoadedServerMods)
                LobbySystem.instance.RequestModReload = true;
            LobbySystem.instance.IsLobbyOwner = false;

            ChatManager.instance.ResetChat();
        }
    }

    [HarmonyPatch(typeof(GameManager), nameof(GameManager.ReturnToMenu))]
    public class LeaveOnEndGame
    {
        static void Prefix()
        {
            if (!LobbySystem.instance.InLobby || LobbySystem.instance.IsLobbyOwner)
                return;

            // Exit the lobby if we actually want to leave.
            if (new StackFrame(2).GetMethod().Name == "Menu")
                LobbySystem.instance.LeaveCurrentLobby();
        }

        static void Postfix()
        {
            if (!LobbySystem.instance.InLobby)
                return;

            if (LobbySystem.instance.IsLobbyOwner)
            {
                LobbySystem.instance.SetLobbyDataDedup("started", "false");
            }

            LobbySystem.instance.SetMemberDataDirect("ready", "no");
        }
    }

    [HarmonyPatch(typeof(ModManager), nameof(ModManager.GetActiveMods))]
    public class ActiveModsPatch
    {
        static bool Prefix(ModManager __instance, ref List<ModInformation> __result)
        {
            if (LobbySystem.instance == null)
                return true;

            if (LobbySystem.instance.LoadedServerMods && LobbySystem.instance.ServerMods.Count > 0)
            {
                __result = new List<ModInformation>();
                foreach (var mod in __instance.mods)
                {
                    if (LobbySystem.instance.ServerMods.Contains(mod.workshopItemId))
                    {
                        __result.Add(mod);
                    }
                }
                return false;
            }

            return true;
        }
    }

    public class LobbySystem : MonoBehaviour
    {
        public static LobbySystem instance;

        public bool PrivateLobby = false;

        public bool ShowOnList = true;

        public bool MidgameJoin = false;

        public string JoinLobbyID = string.Empty;

        public bool InLobby = false;

        public bool LobbyDataReady = false;

        public string LobbyMemberCap = "250";

        public CSteamID ActualLobbyID = CSteamID.Nil;

        public bool IsLobbyOwner = false;

        // FIXME: A stack is maybe overkill. There are only 3 menu states.
        public Stack<string> GUIStack = new Stack<string>();

        public CSteamID OwnerID = CSteamID.Nil;

        public bool ReadyToPlay = false;

        public List<PublishedFileId_t> ServerMods = new List<PublishedFileId_t>();

        public List<PublishedFileId_t> ModsToDownload = new List<PublishedFileId_t>();

        public bool LoadedServerMods = false;

        public bool RequestModReload = false;

        public Texture2D LobbyBackground = new Texture2D(1, 1);

        public Texture2D ProgressTexture = new Texture2D(1, 1);

        public List<CSteamID> OpenLobbies = new List<CSteamID>();

        public CSteamID LobbyView = CSteamID.Nil;

        public List<CSteamID> CurrentKickedMembers = new List<CSteamID>();

        public CSteamID KickPrompt = CSteamID.Nil;

        public string NotificationText = string.Empty;

        public bool nameTagsEnabled = true;

        public bool nameTagsForTeamOnly = false;

        public List<GameObject> sortedModdedVehicles = new List<GameObject>();

        public Dictionary<string, Tuple<String, float>> LobbySetCache = new Dictionary<string, Tuple<String, float>>();

        public Dictionary<string, Tuple<String, float>> LobbySetMemberCache = new Dictionary<string, Tuple<String, float>>();

        public static readonly float SET_DEADLINE = 5f; // Seconds

        public bool IntentionToStart = false;

        public bool HasCommittedToStart = false;

        private void Awake()
        {
            instance = this;

            LobbyBackground.SetPixel(0, 0, Color.black);
            LobbyBackground.Apply();

            ProgressTexture.SetPixel(0, 0, Color.green);
            ProgressTexture.Apply();
        }

        public string DirectPort = "7777";
        public string DirectIP = "127.0.0.1:7777";
        public string DirectName = Environment.UserName;

        public CSteamID GetSelfId()
        {
            return DirectNetTransport.IsDirectMode ? DirectNetTransport.LocalId : SteamUser.GetSteamID();
        }

        public string GetLobbyDataValue(string key)
        {
            return DirectNetTransport.IsDirectMode ? DirectNetTransport.GetLobbyData(key) : SteamMatchmaking.GetLobbyData(ActualLobbyID, key);
        }

        public string GetMemberDataValue(CSteamID memberId, string key)
        {
            return DirectNetTransport.IsDirectMode ? DirectNetTransport.GetMemberData(memberId, key) : SteamMatchmaking.GetLobbyMemberData(ActualLobbyID, memberId, key);
        }

        public string GetMemberName(CSteamID memberId)
        {
            return DirectNetTransport.IsDirectMode ? DirectNetTransport.GetMemberName(memberId) : SteamFriends.GetFriendPersonaName(memberId);
        }

        public void SetMemberDataDirect(string key, string value)
        {
            if (DirectNetTransport.IsDirectMode)
            {
                if (!DirectNetTransport.MemberData.TryGetValue(DirectNetTransport.LocalId.m_SteamID, out var dict))
                {
                    dict = new Dictionary<string, string>();
                    DirectNetTransport.MemberData[DirectNetTransport.LocalId.m_SteamID] = dict;
                }
                dict[key] = value;

                var msg = new JSONObject();
                msg["type"] = "memberData";
                msg["id"] = DirectNetTransport.LocalId.m_SteamID.ToString();
                msg["k"] = key;
                msg["v"] = value;
                if (DirectNetTransport.IsHost)
                    DirectNetTransport.BroadcastLobbyJson(msg.ToString());
                else
                    DirectNetTransport.SendLobbyJsonToHost(msg.ToString());
                return;
            }
            SteamMatchmaking.SetLobbyMemberData(ActualLobbyID, key, value);
        }

        public void LeaveCurrentLobby()
        {
            if (DirectNetTransport.IsDirectMode)
            {
                DirectNetTransport.Stop();
                InLobby = false;
                ReadyToPlay = true;
                LobbyDataReady = false;
                if (LoadedServerMods)
                    RequestModReload = true;
                IsLobbyOwner = false;
                ChatManager.instance.ResetChat();
                return;
            }
            SteamMatchmaking.LeaveLobby(ActualLobbyID);
        }

        private void Start()
        {
            if (SteamManager.Initialized)
            {
                Callback<LobbyEnter_t>.Create(OnLobbyEnter);
                Callback<DownloadItemResult_t>.Create(OnItemDownload);
                Callback<LobbyMatchList_t>.Create(OnLobbyList);
                Callback<LobbyDataUpdate_t>.Create(OnLobbyData);
            }
        }

        public List<CSteamID> GetLobbyMembers()
        {
            if (DirectNetTransport.IsDirectMode)
            {
                return DirectNetTransport.Members.Where(m => !CurrentKickedMembers.Contains(m)).ToList();
            }

            int len = SteamMatchmaking.GetNumLobbyMembers(ActualLobbyID);
            var ret = new List<CSteamID>(len);

            for (int i = 0; i < len; i++)
            {
                var member = SteamMatchmaking.GetLobbyMemberByIndex(ActualLobbyID, i);
                if (!CurrentKickedMembers.Contains(member))
                    ret.Add(member);
            }

            return ret;
        }

        public void SetLobbyDataDedup(string key, string value) {
            if (!InLobby || !LobbyDataReady || !IsLobbyOwner)
                return;

            // De-dup any lobby values since apparently Steam doesn't do that for you.
            if (LobbySetCache.TryGetValue(key, out Tuple<String, float> oldValue) && oldValue.Item1 == value && Time.time < oldValue.Item2)
                return;

            if (DirectNetTransport.IsDirectMode)
            {
                DirectNetTransport.LobbyData[key] = value;
                var msg = new JSONObject();
                msg["type"] = "lobbyData";
                msg["k"] = key;
                msg["v"] = value;
                DirectNetTransport.BroadcastLobbyJson(msg.ToString());
            }
            else
            {
                SteamMatchmaking.SetLobbyData(ActualLobbyID, key, value);
            }
            LobbySetCache[key] = new Tuple<String, float>(value, Time.time + SET_DEADLINE);
        }

        public void SetLobbyMemberDataDedup(string key, string value) {
            if (!InLobby || !LobbyDataReady)
                return;

            // De-dup any lobby values since apparently Steam doesn't do that for you.
            if (LobbySetMemberCache.TryGetValue(key, out Tuple<String, float> oldValue) && oldValue.Item1 == value && Time.time < oldValue.Item2)
                return;

            SetMemberDataDirect(key, value);
            LobbySetMemberCache[key] = new Tuple<String, float>(value, Time.time + SET_DEADLINE);
        }

        private void OnLobbyData(LobbyDataUpdate_t pCallback)
        {
            var lobby = new CSteamID(pCallback.m_ulSteamIDLobby);

            if (pCallback.m_bSuccess == 0 || SteamMatchmaking.GetLobbyDataCount(lobby) == 0 || SteamMatchmaking.GetLobbyData(lobby, "hidden") == "true")
                OpenLobbies.Remove(lobby);
        }

        private void OnLobbyEnter(LobbyEnter_t pCallback)
        {
            Plugin.logger.LogInfo("Joined lobby!");
            CurrentKickedMembers.Clear();
            LobbySetCache.Clear();
            RequestModReload = false;
            LoadedServerMods = false;

            if (pCallback.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                NotificationText = "Unknown error joining lobby. (Does it still exist?)";
                InLobby = false;
                return;
            }

            LobbyDataReady = true;
            ActualLobbyID = new CSteamID(pCallback.m_ulSteamIDLobby);

            ChatManager.instance.PushLobbyChatMessage($"Welcome to the lobby! Press {ChatManager.instance.GlobalChatKeybind} to chat.");

            if (IsLobbyOwner)
            {
                OwnerID = SteamUser.GetSteamID();
                SetLobbyDataDedup("owner", OwnerID.ToString());
                SetLobbyDataDedup("build_id", Plugin.BuildGUID);
                if (!ShowOnList)
                    SetLobbyDataDedup("hidden", "true");
                if (MidgameJoin)
                    SetLobbyDataDedup("hotjoin", "true");
                if (nameTagsEnabled)
                    SetLobbyDataDedup("nameTags","true");
                if (nameTagsForTeamOnly)
                    SetLobbyDataDedup("nameTagsForTeamOnly", "true");

                bool needsToReload = false;
                List<PublishedFileId_t> mods = new List<PublishedFileId_t>();

                foreach (var mod in ModManager.instance.GetActiveMods())
                {
                    if (mod.workshopItemId.ToString() == "0")
                    {
                        mod.enabled = false;
                        needsToReload = true;
                    }
                    else
                        mods.Add(mod.workshopItemId);
                }

                if (needsToReload)
                    ModManager.instance.ReloadModContent();
                SetLobbyDataDedup("owner", OwnerID.ToString());
                SetLobbyDataDedup("mods", string.Join(",", mods.ToArray()));
                SteamMatchmaking.SetLobbyMemberData(ActualLobbyID, "loaded", "yes");
                SetLobbyDataDedup("started", "false");
            }
            else
            {
                OwnerID = new CSteamID(ulong.Parse(SteamMatchmaking.GetLobbyData(ActualLobbyID, "owner")));
                Plugin.logger.LogInfo($"Host ID: {OwnerID}");

                MainMenu.instance.OpenPageIndex(MainMenu.PAGE_INSTANT_ACTION);
                ReadyToPlay = false;

                if (Plugin.BuildGUID != SteamMatchmaking.GetLobbyData(ActualLobbyID, "build_id"))
                {
                    Plugin.logger.LogInfo("Build ID mismatch! Leaving lobby.");
                    NotificationText = "You cannot join this lobby because you and the host are using different versions of RavenM.";
                    SteamMatchmaking.LeaveLobby(ActualLobbyID);
                    return;
                }

                ServerMods.Clear();
                ModsToDownload.Clear();
                string[] mods = SteamMatchmaking.GetLobbyData(ActualLobbyID, "mods").Split(',');
                foreach (string mod_str in mods)
                {
                    if (mod_str == string.Empty)
                        continue;
                    PublishedFileId_t mod_id = new PublishedFileId_t(ulong.Parse(mod_str));
                    if (mod_id.ToString() == "0")
                        continue;

                    ServerMods.Add(mod_id);

                    bool alreadyHasMod = false;
                    foreach (var mod in ModManager.instance.mods)
                    {
                        if (mod.workshopItemId == mod_id)
                        {
                            alreadyHasMod = true;
                            break;
                        }
                    }

                    if (!alreadyHasMod)
                    {
                        ModsToDownload.Add(mod_id);
                    }
                }
                SteamMatchmaking.SetLobbyMemberData(ActualLobbyID, "modsDownloaded", (ServerMods.Count - ModsToDownload.Count).ToString());
                TriggerModRefresh();
                bool nameTagsConverted = bool.TryParse(SteamMatchmaking.GetLobbyData(ActualLobbyID, "nameTags"),out bool nameTagsOn);
                if (nameTagsConverted)
                {
                    nameTagsEnabled = nameTagsOn;
                }
                else
                {
                    nameTagsEnabled = false;
                }
                bool nameTagsTeamOnlyConverted = bool.TryParse(SteamMatchmaking.GetLobbyData(ActualLobbyID, "nameTagsForTeamOnly"), out bool nameTagsForTeamOnlyOn);
                if (nameTagsTeamOnlyConverted)
                {
                    nameTagsForTeamOnly = nameTagsForTeamOnlyOn;
                }
                else
                {
                    nameTagsForTeamOnly = false;
                }
                if (SteamMatchmaking.GetLobbyData(ActualLobbyID, "started") == "yes" && SteamMatchmaking.GetLobbyData(ActualLobbyID, "hotjoin") != "true")
                {
                    Plugin.logger.LogInfo("The game has already started :( Leaving lobby.");
                    NotificationText = "This lobby has already started a match and has disabled mid-game joining or is playing a gamemode that does not support it.";
                    SteamMatchmaking.LeaveLobby(ActualLobbyID);
                    return;
                }
            }
        }

        private void OnItemDownload(DownloadItemResult_t pCallback)
        {
            Plugin.logger.LogInfo($"Downloaded mod! {pCallback.m_nPublishedFileId}");
            if (ModsToDownload.Contains(pCallback.m_nPublishedFileId))
            {
                var mod = (ModInformation)typeof(ModManager).GetMethod("AddWorkshopItemAsMod", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(ModManager.instance, new object[] { pCallback.m_nPublishedFileId });
                mod.hideInModList = true;
                mod.enabled = false;

                ModsToDownload.Remove(pCallback.m_nPublishedFileId);

                if (InLobby && LobbyDataReady)
                    SteamMatchmaking.SetLobbyMemberData(ActualLobbyID, "modsDownloaded", (ServerMods.Count - ModsToDownload.Count).ToString());

                TriggerModRefresh();
            }
        }

        public void TriggerModRefresh()
        {
            if (ModsToDownload.Count == 0)
            {
                Plugin.logger.LogInfo($"All server mods downloaded.");

                if (InLobby && LobbyDataReady && !IsLobbyOwner)
                {
                    List<bool> oldState = new List<bool>();

                    foreach (var mod in ModManager.instance.mods)
                    {
                        oldState.Add(mod.enabled);

                        mod.enabled = ServerMods.Contains(mod.workshopItemId);
                    }

                    // Clones the list of enabled mods.
                    ModManager.instance.ReloadModContent();
                    LoadedServerMods = true;

                    for (int i = 0; i < ModManager.instance.mods.Count; i++)
                        ModManager.instance.mods[i].enabled = oldState[i];
                }
            }
            else
            {
                var mod_id = ModsToDownload[0];
                bool isDownloading = SteamUGC.DownloadItem(mod_id, true);
                Plugin.logger.LogInfo($"Downloading mod with id: {mod_id} -- {isDownloading}");
            }
        }

        private static T GetMenuField<T>(InstantActionConfigMenu menu, string fieldName)
        {
            return (T)typeof(InstantActionConfigMenu).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(menu);
        }

        private static T GetObjProp<T>(object obj, string propName)
        {
            return (T)obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public).GetValue(obj);
        }

        private static void SetObjProp(object obj, string propName, object val)
        {
            obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public).SetValue(obj, val);
        }

        private static MapEntryData FindMatchingMap(string sceneName, string displayName, string modIdStr)
        {
            ulong.TryParse(modIdStr, out ulong modId);
            var allMaps = ModManager.AllAvailableMaps().ToList();

            if (modId != 0)
            {
                var modMatch = allMaps.FirstOrDefault(m =>
                    m.sourceMod != null && m.sourceMod.workshopItemId.m_PublishedFileId == modId &&
                    ((!string.IsNullOrEmpty(displayName) && m.metaData.displayName == displayName) || m.sceneName == sceneName));
                if (modMatch != null)
                    return modMatch;
            }

            if (!string.IsNullOrEmpty(displayName))
            {
                var exactMatch = allMaps.FirstOrDefault(m => m.sceneName == sceneName && m.metaData.displayName == displayName);
                if (exactMatch != null)
                    return exactMatch;
            }

            if (!string.IsNullOrEmpty(sceneName))
            {
                var sceneMatch = allMaps.FirstOrDefault(m => m.sceneName == sceneName);
                if (sceneMatch != null)
                    return sceneMatch;

                return GameManager.ResolveMapByName(sceneName, null);
            }

            return null;
        }

        private void StartAsClient()
        {
            ReadyToPlay = true;
            //No initial bots! Many errors otherwise!
            var menu = InstantActionConfigMenu.instance;
            var targetMap = FindMatchingMap(GetLobbyDataValue("loadedLevelScene"), GetLobbyDataValue("customMap"), GetLobbyDataValue("customMapMod"));
            if (targetMap != null)
                menu.SelectMap(targetMap);
            SetObjProp(GetMenuField<object>(menu, "botAmountEagleIF"), "text", "0");
            SetObjProp(GetMenuField<object>(menu, "botAmountRavenIF"), "text", "0");
            menu.StartGame();
        }

        private void OnLobbyList(LobbyMatchList_t pCallback)
        {
            Plugin.logger.LogInfo("Got lobby list.");

            OpenLobbies.Clear();
            for (int i = 0; i < pCallback.m_nLobbiesMatching; i++)
            {
                var lobby = SteamMatchmaking.GetLobbyByIndex(i);
                Plugin.logger.LogInfo($"Requesting lobby data for {lobby} -- {SteamMatchmaking.RequestLobbyData(lobby)}");
                OpenLobbies.Add(lobby);
            }
        }

        private void ProcessDirectLobbyMessages()
        {
            while (DirectNetTransport.LobbyQueue.TryDequeue(out var frame))
            {
                string jsonStr = System.Text.Encoding.UTF8.GetString(frame.Payload);
                var node = JSON.Parse(jsonStr);
                if (node == null) continue;
                string msgType = node["type"];

                if (DirectNetTransport.IsHost)
                {
                    if (msgType == "hello")
                    {
                        var clientId = new CSteamID(frame.SenderId);
                        string clientName = node["name"];
                        if (!DirectNetTransport.Members.Contains(clientId))
                            DirectNetTransport.Members.Add(clientId);
                        DirectNetTransport.MemberNames[frame.SenderId] = clientName;
                        if (!DirectNetTransport.MemberData.ContainsKey(frame.SenderId))
                            DirectNetTransport.MemberData[frame.SenderId] = new Dictionary<string, string>();

                        // Send full lobby state to new client
                        var welcome = new JSONObject();
                        welcome["type"] = "welcome";
                        welcome["yourId"] = frame.SenderId.ToString();

                        var lData = new JSONObject();
                        foreach (var kv in DirectNetTransport.LobbyData)
                            lData[kv.Key] = kv.Value;
                        welcome["lobbyData"] = lData;

                        var mArr = new JSONArray();
                        foreach (var m in DirectNetTransport.Members)
                        {
                            var mObj = new JSONObject();
                            mObj["id"] = m.m_SteamID.ToString();
                            mObj["name"] = DirectNetTransport.GetMemberName(m);
                            var md = new JSONObject();
                            if (DirectNetTransport.MemberData.TryGetValue(m.m_SteamID, out var dict))
                                foreach (var kv in dict) md[kv.Key] = kv.Value;
                            mObj["data"] = md;
                            mArr.Add(mObj);
                        }
                        welcome["members"] = mArr;
                        DirectNetTransport.SendLobbyJsonToClient(frame.SenderId, welcome.ToString());

                        // Notify existing clients
                        var join = new JSONObject();
                        join["type"] = "memberJoin";
                        join["id"] = frame.SenderId.ToString();
                        join["name"] = clientName;
                        DirectNetTransport.BroadcastLobbyJson(join.ToString(), exceptClientId: frame.SenderId);
                    }
                    else if (msgType == "memberData")
                    {
                        string k = node["k"];
                        string v = node["v"];
                        if (!DirectNetTransport.MemberData.TryGetValue(frame.SenderId, out var dict))
                        {
                            dict = new Dictionary<string, string>();
                            DirectNetTransport.MemberData[frame.SenderId] = dict;
                        }
                        dict[k] = v;

                        var relay = new JSONObject();
                        relay["type"] = "memberData";
                        relay["id"] = frame.SenderId.ToString();
                        relay["k"] = k;
                        relay["v"] = v;
                        DirectNetTransport.BroadcastLobbyJson(relay.ToString(), exceptClientId: frame.SenderId);
                    }
                    else if (msgType == "disconnect")
                    {
                        var clientId = new CSteamID(frame.SenderId);
                        DirectNetTransport.Members.Remove(clientId);
                        DirectNetTransport.MemberNames.Remove(frame.SenderId);
                        DirectNetTransport.MemberData.Remove(frame.SenderId);
                        DirectNetTransport.BroadcastLobbyJson(jsonStr, exceptClientId: frame.SenderId);
                    }
                }
                else
                {
                    if (msgType == "welcome")
                    {
                        ulong myId = ulong.Parse(node["yourId"]);
                        var field = typeof(DirectNetTransport).GetProperty("LocalId", BindingFlags.Public | BindingFlags.Static);
                        field?.SetValue(null, new CSteamID(myId));

                        DirectNetTransport.LobbyData.Clear();
                        foreach (var kv in node["lobbyData"].AsObject)
                            DirectNetTransport.LobbyData[kv.Key] = kv.Value;

                        DirectNetTransport.Members.Clear();
                        DirectNetTransport.MemberNames.Clear();
                        DirectNetTransport.MemberData.Clear();
                        foreach (JSONNode mNode in node["members"].AsArray)
                        {
                            ulong id = ulong.Parse(mNode["id"]);
                            DirectNetTransport.Members.Add(new CSteamID(id));
                            DirectNetTransport.MemberNames[id] = mNode["name"];
                            var dict = new Dictionary<string, string>();
                            foreach (var kv in mNode["data"].AsObject)
                                dict[kv.Key] = kv.Value;
                            DirectNetTransport.MemberData[id] = dict;
                        }

                        OwnerID = DirectNetTransport.HostId;
                        LobbyDataReady = true;
                        LoadedServerMods = true;
                        SetMemberDataDirect("loaded", "yes");
                    }
                    else if (msgType == "lobbyData")
                    {
                        DirectNetTransport.LobbyData[node["k"]] = node["v"];
                    }
                    else if (msgType == "memberData")
                    {
                        ulong id = ulong.Parse(node["id"]);
                        if (!DirectNetTransport.MemberData.TryGetValue(id, out var dict))
                        {
                            dict = new Dictionary<string, string>();
                            DirectNetTransport.MemberData[id] = dict;
                        }
                        dict[node["k"]] = node["v"];
                    }
                    else if (msgType == "memberJoin")
                    {
                        ulong id = ulong.Parse(node["id"]);
                        var cid = new CSteamID(id);
                        if (!DirectNetTransport.Members.Contains(cid))
                            DirectNetTransport.Members.Add(cid);
                        DirectNetTransport.MemberNames[id] = node["name"];
                        if (!DirectNetTransport.MemberData.ContainsKey(id))
                            DirectNetTransport.MemberData[id] = new Dictionary<string, string>();
                    }
                    else if (msgType == "disconnect")
                    {
                        ulong id = ulong.Parse(node["id"]);
                        DirectNetTransport.Members.Remove(new CSteamID(id));
                        DirectNetTransport.MemberNames.Remove(id);
                        DirectNetTransport.MemberData.Remove(id);
                    }
                }
            }
        }

        private void Update()
        {
            if (DirectNetTransport.IsDirectMode)
                ProcessDirectLobbyMessages();

            if (GameManager.instance == null || GameManager.IsIngame(out _) || GameManager.IsInLoadingScreen())
                return;

            if (Input.GetKeyDown(KeyCode.M) && !InLobby)
            {
                if (GUIStack.Count == 0)
                    GUIStack.Push("Main");
                else
                    GUIStack.Clear();
            }

            if (MainMenu.instance != null
                && (int)typeof(MainMenu).GetField("page", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(MainMenu.instance) < MainMenu.PAGE_INSTANT_ACTION
                && InLobby)
                MainMenu.instance.OpenPageIndex(MainMenu.PAGE_INSTANT_ACTION);

            if (LoadedServerMods && RequestModReload)
            {
                LoadedServerMods = false;
                RequestModReload = false;
                ModManager.instance.ReloadModContent();
            }

            if (!LobbyDataReady)
                return;

            // TODO: Ok. This is really bad. We should either:
            // A) Update the menu items only when they are changed, or,
            // B) Sidestep the menu entirely, and send the game information
            //     when the host starts.
            // The latter option is the cleanest and most efficient way, but
            // the former at least has visual input for the non-host clients,
            // which is also important.
            // InstantActionMaps.instance.gameModeDropdown.value = 0;
            var menu = InstantActionConfigMenu.instance;
            if (menu == null)
                return;

            var playerTeamDD = GetMenuField<object>(menu, "playerTeamDD");
            // Don't allow spectator.
            if (GetObjProp<int>(playerTeamDD, "value") == 2)
            {
                SetObjProp(playerTeamDD, "value", 0);
            }
            SetLobbyMemberDataDedup("team", GetObjProp<int>(playerTeamDD, "value") == 0 ? "<color=blue>E</color>" : "<color=red>R</color>");
            
            var nightToggle = GetMenuField<UnityEngine.UI.Toggle>(menu, "nightToggle");
            var botAmountEagleIF = GetMenuField<object>(menu, "botAmountEagleIF");
            var botAmountRavenIF = GetMenuField<object>(menu, "botAmountRavenIF");
            var respawnTimeIF = GetMenuField<object>(menu, "respawnTimeIF");
            var gameLengthDD = GetMenuField<object>(menu, "gameLengthDD");
            var selectedMap = GetMenuField<MapEntryData>(menu, "selectedMap");

            if (IsLobbyOwner)
            {
                SetLobbyDataDedup("gameMode", menu.selectedGameMode != null ? menu.selectedGameMode.name : string.Empty);
                SetLobbyDataDedup("nightMode", nightToggle.isOn.ToString());
                SetLobbyDataDedup("botNumberEagle", GetObjProp<string>(botAmountEagleIF, "text"));
                SetLobbyDataDedup("botNumberRaven", GetObjProp<string>(botAmountRavenIF, "text"));
                SetLobbyDataDedup("respawnTime", GetObjProp<string>(respawnTimeIF, "text"));
                SetLobbyDataDedup("gameLength", GetObjProp<int>(gameLengthDD, "value").ToString());
                SetLobbyDataDedup("loadedLevelScene", selectedMap != null ? selectedMap.sceneName : string.Empty);
                SetLobbyDataDedup("customMap", selectedMap != null ? selectedMap.metaData.displayName : string.Empty);
                SetLobbyDataDedup("customMapMod", selectedMap != null && selectedMap.sourceMod != null ? selectedMap.sourceMod.workshopItemId.ToString() : "0");
                // For SpecOps.
                if (menu.selectedGameMode != null && menu.selectedGameMode.legacyType == GameModeType.SpecOps)
                {
                    SetLobbyDataDedup("team", GetObjProp<int>(playerTeamDD, "value").ToString());
                }

                for (int i = 0; i < 2; i++)
                {
                    var teamInfo = GameManager.instance.gameInfo.team[i];

                    var weapons = new List<int>();
                    foreach (var weapon in teamInfo.availableWeapons.All())
                    {
                        weapons.Add(weapon.nameHash);
                    }
                    string weaponString = string.Join(",", weapons.ToArray());
                    SetLobbyDataDedup(i + "weapons", weaponString);

                    foreach (var vehicleSlot in teamInfo.vehicleSlot)
                    {
                        var type = vehicleSlot.Key;
                        var prefab = vehicleSlot.Value.All().FirstOrDefault()?.prefab;

                        bool isDefault = true; // Default vehicle.
                        int idx = Array.IndexOf(ActorManager.instance.defaultVehiclePrefabs, prefab);

                        if (idx == -1)
                        {
                            isDefault = false;
                            idx = sortedModdedVehicles.IndexOf(prefab);
                        }

                        SetLobbyDataDedup(i + "vehicle_" + type, prefab == null ? "NULL" : isDefault + "," + idx);
                    }

                    foreach (var turretSlot in teamInfo.turretSlot)
                    {
                        var type = turretSlot.Key;
                        var prefab = turretSlot.Value.All().FirstOrDefault()?.prefab;

                        bool isDefault = true; // Default turret.
                        int idx = Array.IndexOf(ActorManager.instance.defaultTurretPrefabs, prefab);

                        if (idx == -1)
                        {
                            isDefault = false;
                            var moddedTurrets = ModManager.AllTurretPrefabs().ToList();
                            moddedTurrets.Sort((x, y) => x.name.CompareTo(y.name));
                            idx = moddedTurrets.IndexOf(prefab);
                        }

                        SetLobbyDataDedup(i + "turret_" + type, prefab == null ? "NULL" : isDefault + "," + idx);
                    }

                    SetLobbyDataDedup(i + "skin", teamInfo.skin != null ? teamInfo.skin.name : string.Empty);
                }

                var enabledMutators = new List<int>();
                ModManager.instance.loadedMutators.Sort((x, y) => x.name.CompareTo(y.name));

                for (int i = 0; i < ModManager.instance.loadedMutators.Count; i++)
                {
                    var mutator = ModManager.instance.loadedMutators.ElementAt(i);

                    if (!GameManager.instance.gameInfo.activeMutators.Contains(mutator))
                        continue;

                    int id = i;

                    enabledMutators.Add(id);

                    var serializedMutators = new JSONArray();
                    foreach (var item in mutator.configuration.GetAllFields())
                    {
                        string val = menu.gameModeConfiguration.SerializeField(item.id) ?? string.Empty;
                        JSONNode node = new JSONString(val);
                        serializedMutators.Add(node);
                    }
                    
                    SetLobbyDataDedup(id + "config", serializedMutators.ToString());
                }
                SetLobbyDataDedup("mutators", string.Join(",", enabledMutators.ToArray()));
            }
            else if (GetMemberDataValue(GetSelfId(), "loaded") == "yes")
            {
                string gameModeName = GetLobbyDataValue("gameMode");
                var targetGameMode = GameManager.AvailableGameModes().FirstOrDefault(gm => gm.name == gameModeName);
                if (targetGameMode != null && menu.selectedGameMode != targetGameMode)
                    menu.SetGameMode(targetGameMode, false);

                if (bool.TryParse(GetLobbyDataValue("nightMode"), out bool nightVal))
                    nightToggle.isOn = nightVal;
                GetMenuField<UnityEngine.UI.Toggle>(menu, "configFlagsToggle").isOn = false;
                string eagleBots = GetLobbyDataValue("botNumberEagle");
                if (!string.IsNullOrEmpty(eagleBots)) SetObjProp(botAmountEagleIF, "text", eagleBots);
                string ravenBots = GetLobbyDataValue("botNumberRaven");
                if (!string.IsNullOrEmpty(ravenBots)) SetObjProp(botAmountRavenIF, "text", ravenBots);
                string respawnStr = GetLobbyDataValue("respawnTime");
                if (!string.IsNullOrEmpty(respawnStr)) SetObjProp(respawnTimeIF, "text", respawnStr);
                if (int.TryParse(GetLobbyDataValue("gameLength"), out int gameLen))
                    SetObjProp(gameLengthDD, "value", gameLen);
                // For SpecOps.
                if (menu.selectedGameMode != null && menu.selectedGameMode.legacyType == GameModeType.SpecOps)
                {
                    if (int.TryParse(GetLobbyDataValue("team"), out int teamVal))
                        SetObjProp(playerTeamDD, "value", teamVal);
                }

                bool doubleCheck = false; //fix for entering into the wrong map with midgame joining

                if (instance.LoadedServerMods)
                {
                    string sceneName = GetLobbyDataValue("loadedLevelScene");
                    string mapDisplayName = GetLobbyDataValue("customMap");
                    string mapModId = GetLobbyDataValue("customMapMod");
                    var mapEntry = FindMatchingMap(sceneName, mapDisplayName, mapModId);
                    if (mapEntry != null && selectedMap != mapEntry)
                    {
                        menu.SelectMap(mapEntry);
                        doubleCheck = true;
                    }
                }


                for (int i = 0; i < 2; i++)
                {
                    var teamInfo = GameManager.instance.gameInfo.team[i];

                    teamInfo.availableWeapons.ClearAll();
                    string[] weapons = GetLobbyDataValue(i + "weapons").Split(',');
                    foreach (string weapon_str in weapons)
                    {
                        if (weapon_str == string.Empty)
                            continue;
                        int hash = int.Parse(weapon_str);
                        var weapon = NetActorController.GetWeaponEntryByHash(hash);
                        if (weapon != null)
                            teamInfo.availableWeapons.SetEntryTier(weapon, RarityTier.Common);
                    }

                    bool changedVehicles = false;
                    foreach (var vehicleType in (VehicleSpawner.VehicleSpawnType[])Enum.GetValues(typeof(VehicleSpawner.VehicleSpawnType)))
                    {
                        var type = vehicleType;
                        var prefab = teamInfo.vehicleSlot[type].All().FirstOrDefault()?.prefab;

                        var targetPrefab = GetLobbyDataValue(i + "vehicle_" + type);

                        GameObject newPrefab = null;
                        if (targetPrefab != "NULL" && !string.IsNullOrEmpty(targetPrefab))
                        {
                            string[] args = targetPrefab.Split(',');
                            bool isDefault = bool.Parse(args[0]);
                            int idx = int.Parse(args[1]);

                            if (isDefault)
                            {
                                if (idx >= 0 && idx < ActorManager.instance.defaultVehiclePrefabs.Length)
                                    newPrefab = ActorManager.instance.defaultVehiclePrefabs[idx];
                            }
                            else
                            {    
                                if (idx >= 0 && idx < sortedModdedVehicles.Count)
                                    newPrefab = sortedModdedVehicles[idx];
                            }
                        }

                        if (prefab != newPrefab)
                            changedVehicles = true;

                        teamInfo.vehicleSlot[type].ClearEntries();
                        if (newPrefab != null)
                            teamInfo.vehicleSlot[type].SetVehicleTier(RarityTier.Common, new VehicleInfo(newPrefab, null));
                    }

                    bool changedTurrets = false;
                    foreach (var turretType in (TurretSpawner.TurretSpawnType[])Enum.GetValues(typeof(TurretSpawner.TurretSpawnType)))
                    {
                        var type = turretType;
                        var prefab = teamInfo.turretSlot[type].All().FirstOrDefault()?.prefab;

                        var targetPrefab = GetLobbyDataValue(i + "turret_" + type);

                        GameObject newPrefab = null;
                        if (targetPrefab != "NULL" && !string.IsNullOrEmpty(targetPrefab))
                        {
                            string[] args = targetPrefab.Split(',');
                            bool isDefault = bool.Parse(args[0]);
                            int idx = int.Parse(args[1]);

                            if (isDefault)
                            {
                                if (idx >= 0 && idx < ActorManager.instance.defaultTurretPrefabs.Length)
                                    newPrefab = ActorManager.instance.defaultTurretPrefabs[idx];
                            }
                            else
                            {
                                var moddedTurrets = ModManager.AllTurretPrefabs().ToList();
                                moddedTurrets.Sort((x, y) => x.name.CompareTo(y.name));
                                if (idx >= 0 && idx < moddedTurrets.Count)
                                    newPrefab = moddedTurrets[idx];
                            }
                        }

                        if (prefab != newPrefab)
                            changedTurrets = true;

                        teamInfo.turretSlot[type].ClearEntries();
                        if (newPrefab != null)
                            teamInfo.turretSlot[type].SetVehicleTier(RarityTier.Common, new VehicleInfo(newPrefab, null));
                    }

                    if (changedVehicles || changedTurrets)
                        GamePreview.UpdatePreview();

                    string skinName = GetLobbyDataValue(i + "skin");
                    if (!string.IsNullOrEmpty(skinName))
                    {
                        var skin = ModManager.instance.actorSkins.FirstOrDefault(s => s.name == skinName);
                        if (skin != null)
                            teamInfo.skin = skin;
                    }
                }

                string[] enabledMutators = GetLobbyDataValue("mutators").Split(',');
                GameManager.instance.gameInfo.activeMutators.Clear();
                foreach (var mutatorStr in enabledMutators)
                {
                    if (mutatorStr == string.Empty)
                        continue;

                    int id = int.Parse(mutatorStr);

                    for (int mutatorIndex = 0; mutatorIndex < ModManager.instance.loadedMutators.Count; mutatorIndex++)
                    {
                        var mutator = ModManager.instance.loadedMutators.ElementAt(mutatorIndex);

                        if (id == mutatorIndex)
                        {
                            GameManager.instance.gameInfo.activeMutators.Add(mutator);

                            string configStr = GetLobbyDataValue(mutatorIndex + "config");

                            JSONArray jsonConfig = JSON.Parse(configStr).AsArray;
                            List<string> configList = new List<string>();

                            foreach (var configItem in jsonConfig)
                            {
                                configList.Add((string)configItem.Value);
                            }

                            string[] config = configList.ToArray();

                            for (int i = 0; i < mutator.configuration.GetAllFields().Count(); i++)
                            {
                                var item = mutator.configuration.GetAllFields().ElementAt(i);
                                if (i < config.Length && !string.IsNullOrEmpty(config[i]))
                                {
                                    menu.gameModeConfiguration.Deserialize(item.id, config[i]);
                                }
                            }
                        }
                    }
                }

                if (doubleCheck)
                    return;

                if (GetLobbyDataValue("started") == "yes")
                {
                    StartAsClient();
                }
            }
        }

        private void OnGUI()
        {
            if (GameManager.instance == null || (GameManager.IsIngame(out _) && LoadoutUi.instance != null && LoadoutUi.HasBeenClosed()))
                return;

            var menu_page = (int)typeof(MainMenu).GetField("page", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(MainMenu.instance);

            if (menu_page != MainMenu.PAGE_INSTANT_ACTION)
                return;

            var lobbyStyle = new GUIStyle(GUI.skin.box);
            lobbyStyle.normal.background = LobbyBackground;

            if (!InLobby && GUIStack.Count == 0 && GameManager.IsInMainMenu())
            {
                if (GUI.Button(new Rect(10f, 10f, 150f, 30f), "RAVENM (M)"))
                {
                    GUIStack.Push("Main");
                }
            }

            if (GameManager.IsInMainMenu() && NotificationText != string.Empty)
            {
                GUILayout.BeginArea(new Rect((Screen.width - 250f) / 2f, (Screen.height - 200f) / 2f, 250f, 200f), string.Empty);
                GUILayout.BeginVertical(lobbyStyle);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label("<color=red>RavenM Message:</color>");
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.Space(7f);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label(NotificationText);
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.Space(15f);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("OK"))
                    NotificationText = string.Empty;
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.EndVertical();
                GUILayout.EndArea();
            }

            if (GameManager.IsInMainMenu() && IntentionToStart)
            {
                GUILayout.BeginArea(new Rect((Screen.width - 250f) / 2f, (Screen.height - 200f) / 2f, 250f, 200f), string.Empty);
                GUILayout.BeginVertical(lobbyStyle);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label("<color=red>RavenM WARNING:</color>");
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.Space(7f);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label("Starting the match before all members have loaded is experimental and may cause inconsistencies. Are you sure?");
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.Space(15f);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("<color=green>CONTINUE</color>")) {
                    HasCommittedToStart = true;
                    IntentionToStart = false;
                    InstantActionConfigMenu.instance.StartGame();
                }
                if (GUILayout.Button("ABORT")) {
                    IntentionToStart = false;
                }
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.EndVertical();
                GUILayout.EndArea();
            }

            if (!InLobby && GUIStack.Count != 0 && GameManager.IsInMainMenu())
            {
                GUILayout.BeginArea(new Rect(10f, 10f, 150f, 10000f), string.Empty);
                GUILayout.BeginVertical(lobbyStyle);

                if (GUIStack.Peek() == "Main")
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    GUILayout.Label($"RavenM");
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    GUILayout.Space(15f);

                    if (GUILayout.Button("HOST"))
                        GUIStack.Push("Host");

                    GUILayout.Space(5f);

                    if (GUILayout.Button("JOIN"))
                        GUIStack.Push("Join");
                }
                else if (GUIStack.Peek() == "Host")
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    GUILayout.Label($"HOST");
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    GUILayout.Space(5f);

                    if (DirectNetTransport.IsDirectMode)
                    {
                        GUILayout.Label("PLAYER NAME:");
                        DirectName = GUILayout.TextField(DirectName);
                        GUILayout.Label("PORT:");
                        DirectPort = GUILayout.TextField(DirectPort);
                    }
                    else
                    {
                        GUILayout.BeginHorizontal();
                            GUILayout.FlexibleSpace();
                                GUILayout.Label($"MEMBER LIMIT: ");
                                LobbyMemberCap = GUILayout.TextField(LobbyMemberCap);
                            GUILayout.FlexibleSpace();
                        GUILayout.EndHorizontal();

                        // Ensure we are working with a valid (positive) integer.
                        for (int i = LobbyMemberCap.Length - 1; i >= 0; i--)
                            if (LobbyMemberCap[i] < '0' || LobbyMemberCap[i] > '9')
                                LobbyMemberCap = LobbyMemberCap.Remove(i, 1);

                        // Trim to max 3 characters.
                        if (LobbyMemberCap.Length > 3)
                            LobbyMemberCap = LobbyMemberCap.Remove(3);

                        PrivateLobby = GUILayout.Toggle(PrivateLobby, "FRIENDS ONLY");

                        ShowOnList = GUILayout.Toggle(ShowOnList, "SHOW ON LOBBY\nLIST");
                    }

                    MidgameJoin = GUILayout.Toggle(MidgameJoin, "JOINABLE\nMIDGAME");


                    GUILayout.Space(7f);
                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    GUILayout.Label($"NAMETAGS");
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    nameTagsEnabled = GUILayout.Toggle(nameTagsEnabled, "ENABLED");

                    nameTagsForTeamOnly = GUILayout.Toggle(nameTagsForTeamOnly, "FOR TEAM ONLY");


                    GUILayout.Space(10f);

                    if (GUILayout.Button("START"))
                    {
                        if (DirectNetTransport.IsDirectMode)
                        {
                            if (!int.TryParse(DirectPort, out int port) || port < 1 || port > 65535)
                                port = 7777;
                            if (DirectNetTransport.StartHost(port, DirectName))
                            {
                                ActualLobbyID = new CSteamID(1);
                                OwnerID = DirectNetTransport.HostId;
                                InLobby = true;
                                IsLobbyOwner = true;
                                LobbyDataReady = true;
                                LoadedServerMods = true;
                                SetMemberDataDirect("loaded", "yes");
                            }
                        }
                        else
                        {
                            // No friends?
                            if (LobbyMemberCap.Length == 0 || int.Parse(LobbyMemberCap) < 2)
                                LobbyMemberCap = "2";

                            // Maximum possible allowed by steam.
                            if (int.Parse(LobbyMemberCap) > 250)
                                LobbyMemberCap = "250";

                            SteamMatchmaking.CreateLobby(PrivateLobby ? ELobbyType.k_ELobbyTypeFriendsOnly : ELobbyType.k_ELobbyTypePublic, int.Parse(LobbyMemberCap));
                            InLobby = true;
                            IsLobbyOwner = true;
                            LobbyDataReady = false;
                        }
                    }

                    GUILayout.Space(3f);

                    if (GUILayout.Button("<color=#888888>BACK</color>"))
                        GUIStack.Pop();
                }
                else if (GUIStack.Peek() == "Join")
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    GUILayout.Label($"JOIN");
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    GUILayout.Space(10f);

                    if (!DirectNetTransport.IsDirectMode && GUILayout.Button("BROWSE"))
                    {
                        OpenLobbies.Clear();
                        SteamMatchmaking.RequestLobbyList();
                        GUIStack.Push("Browse");
                    }

                    GUILayout.Space(5f);

                    if (GUILayout.Button("DIRECT CONNECT"))
                        GUIStack.Push("Direct");

                    GUILayout.Space(3f);

                    if (GUILayout.Button("<color=#888888>BACK</color>"))
                        GUIStack.Pop();
                }
                else if (GUIStack.Peek() == "Direct")
                {
                    GUILayout.BeginHorizontal();
                        GUILayout.FlexibleSpace();
                            GUILayout.Label($"DIRECT CONNECT");
                        GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    GUILayout.Space(10f);

                    if (DirectNetTransport.IsDirectMode)
                    {
                        GUILayout.Label("PLAYER NAME:");
                        DirectName = GUILayout.TextField(DirectName);
                        GUILayout.Label("IP:PORT:");
                        DirectIP = GUILayout.TextField(DirectIP);

                        if (!string.IsNullOrEmpty(DirectNetTransport.LastError))
                            GUILayout.Label($"<color=red>{DirectNetTransport.LastError}</color>");

                        GUILayout.Space(10f);

                        if (GUILayout.Button("CONNECT"))
                        {
                            string ip = DirectIP.Trim();
                            int port = 7777;
                            if (ip.Contains(":"))
                            {
                                var parts = ip.Split(':');
                                ip = parts[0];
                                int.TryParse(parts[1], out port);
                            }
                            if (DirectNetTransport.ConnectClient(ip, port, DirectName))
                            {
                                ActualLobbyID = new CSteamID(1);
                                OwnerID = DirectNetTransport.HostId;
                                InLobby = true;
                                IsLobbyOwner = false;
                                LobbyDataReady = false;
                            }
                        }
                    }
                    else
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.FlexibleSpace();
                        GUILayout.Label($"LOBBY ID");
                        GUILayout.FlexibleSpace();
                        GUILayout.EndHorizontal();

                        JoinLobbyID = GUILayout.TextField(JoinLobbyID);

                        GUILayout.Space(15f);

                        if (GUILayout.Button("START"))
                        {
                            if (uint.TryParse(JoinLobbyID, out uint idLong))
                            {
                                CSteamID lobbyId = new CSteamID(new AccountID_t(idLong), (uint)EChatSteamIDInstanceFlags.k_EChatInstanceFlagLobby | (uint)EChatSteamIDInstanceFlags.k_EChatInstanceFlagMMSLobby, EUniverse.k_EUniversePublic, EAccountType.k_EAccountTypeChat);
                                SteamMatchmaking.JoinLobby(lobbyId);
                                InLobby = true;
                                IsLobbyOwner = false;
                                LobbyDataReady = false;
                            }
                        }
                    }

                    GUILayout.Space(3f);

                    if (GUILayout.Button("<color=#888888>BACK</color>"))
                        GUIStack.Pop();
                }
                else if (GUIStack.Peek() == "Browse")
                {
                    GUILayout.BeginHorizontal();
                        GUILayout.FlexibleSpace();
                            GUILayout.Label($"BROWSE");
                        GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    GUILayout.Space(10f);

                    if (GUILayout.Button("REFRESH"))
                    {
                        OpenLobbies.Clear();
                        SteamMatchmaking.RequestLobbyList();
                    }

                    GUILayout.Space(10f);

                    GUILayout.BeginHorizontal();
                        GUILayout.FlexibleSpace();
                            GUILayout.Label($"LOBBIES - ({OpenLobbies.Count})");
                        GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    foreach (var lobby in OpenLobbies)
                    {
                        var owner = SteamMatchmaking.GetLobbyData(lobby, "owner");

                        bool hasData = false;
                        string name = "<color=#777777>Loading...</color>";
                        if (owner != string.Empty)
                        {
                            var ownerId = new CSteamID(ulong.Parse(owner));
                            hasData = !SteamFriends.RequestUserInformation(ownerId, true);
                            if (hasData)
                            {
                                name = SteamFriends.GetFriendPersonaName(ownerId);
                                if (name.Length > 10)
                                {
                                    name = name.Substring(0, 10) + "...";
                                }
                                name += $" - ({SteamMatchmaking.GetNumLobbyMembers(lobby)}/{SteamMatchmaking.GetLobbyMemberLimit(lobby)})";
                            }  
                        }

                        if (GUILayout.Button($"{name}") && hasData)
                        {
                            LobbyView = lobby;
                            GUIStack.Push("Lobby View");
                        }
                    }

                    GUILayout.Space(3f);

                    if (GUILayout.Button("<color=#888888>BACK</color>"))
                        GUIStack.Pop();
                }
                else if (GUIStack.Peek() == "Lobby View")
                {
                    var owner = new CSteamID(ulong.Parse(SteamMatchmaking.GetLobbyData(LobbyView, "owner")));
                    var name = SteamFriends.GetFriendPersonaName(owner);

                    GUILayout.BeginHorizontal();
                        GUILayout.FlexibleSpace();
                            GUILayout.Label($"{name}'s");
                        GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    GUILayout.BeginHorizontal();
                        GUILayout.FlexibleSpace();
                            GUILayout.Label($"LOBBY");
                        GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    GUILayout.Space(10f);

                    if (GUILayout.Button("REFRESH"))
                    {
                        SteamMatchmaking.RequestLobbyData(LobbyView);
                    }

                    GUILayout.Space(10f);

                    GUILayout.Label($"MEMBERS: {SteamMatchmaking.GetNumLobbyMembers(LobbyView)}/{SteamMatchmaking.GetLobbyMemberLimit(LobbyView)}");

                    var modList = SteamMatchmaking.GetLobbyData(LobbyView, "mods");
                    var modCount = modList != string.Empty ? modList.Split(',').Length : 0;
                    GUILayout.Label($"MODS: {modCount}");

                    GUILayout.Label($"BOTS: {SteamMatchmaking.GetLobbyData(LobbyView, "botNumberField")}");

                    var map = SteamMatchmaking.GetLobbyData(LobbyView, "customMap");
                    map = map != string.Empty ? map : "Default";
                    GUILayout.Label($"MAP: {map}");

                    var status = SteamMatchmaking.GetLobbyData(LobbyView, "started") == "yes" ? "<color=green>In-game</color>" : "Configuring";
                    GUILayout.Label($"STATUS: {status}");

                    GUILayout.Space(10f);

                    if (Plugin.BuildGUID != SteamMatchmaking.GetLobbyData(LobbyView, "build_id"))
                    {
                        GUILayout.Label("<color=red>This lobby is running on a different version of RavenM!</color>");
                    }
                    else if (GUILayout.Button("JOIN"))
                    {
                        SteamMatchmaking.JoinLobby(LobbyView);
                        InLobby = true;
                        IsLobbyOwner = false;
                        LobbyDataReady = false;
                    }

                    GUILayout.Space(3f);

                    if (GUILayout.Button("<color=#888888>BACK</color>"))
                        GUIStack.Pop();
                }

                GUILayout.EndVertical();
                GUILayout.EndArea();
            }

            if (InLobby && LobbyDataReady)
            {
                if (!IngameNetManager.instance.IsClient)
                {
                    if (ChatManager.instance.SelectedChatPosition == 1) // Position to the right
                    {
                        ChatManager.instance.CreateChatArea(true, 300f, 400f, 570f, Screen.width - 310f);
                    }
                    else
                    {
                        ChatManager.instance.CreateChatArea(true, 300f, 400f, 570f);
                    }
                }

                GUILayout.BeginArea(new Rect(10f, 10f, 150f, 10000f), string.Empty);
                GUILayout.BeginVertical(lobbyStyle);

                var members = GetLobbyMembers();
                int len = members.Count;

                if (GameManager.IsInMainMenu() && GUILayout.Button("<color=red>LEAVE</color>"))
                {
                    LeaveCurrentLobby();
                }

                GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                        GUILayout.Label(DirectNetTransport.IsDirectMode ? $"DIRECT LOBBY ({len})" : $"LOBBY - {len}/{SteamMatchmaking.GetLobbyMemberLimit(ActualLobbyID)}");
                    GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.Space(5f);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label(DirectNetTransport.IsDirectMode ? $"Port: {DirectPort}" : ActualLobbyID.GetAccountID().ToString());
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                if (!DirectNetTransport.IsDirectMode && GameManager.IsInMainMenu() && GUILayout.Button("COPY ID"))
                {
                    GUIUtility.systemCopyBuffer = ActualLobbyID.GetAccountID().ToString();
                }

                GUILayout.Space(15f);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label("MEMBERS:");
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                for (int i = 0; i < len; i++)
                {
                    var memberId = members[i];

                    string team = GetMemberDataValue(memberId, "team");
                    string name = GetMemberName(memberId);

                    string modsDownloaded = GetMemberDataValue(memberId, "modsDownloaded");
                    // Can't use ServerMods.Count for the lobby owner.
                    string totalMods = GetLobbyDataValue("mods").Split(',').Length.ToString();

                    var readyColor = (GameManager.IsInMainMenu() ? GetMemberDataValue(memberId, "loaded") == "yes" 
                                                                    : GetMemberDataValue(memberId, "ready") == "yes") 
                                                                    ? "green" : "red";

                    if (memberId != KickPrompt)
                    {
                        GUILayout.BeginHorizontal();
                        if (GetMemberDataValue(memberId, "loaded") == "yes")
                            GUILayout.Box(team);
                        else
                            GUILayout.Box($"({modsDownloaded}/{totalMods})");
                        GUILayout.FlexibleSpace();
                        GUILayout.Box($"<color={readyColor}>{name}</color>");
                        GUILayout.FlexibleSpace();
                        GUILayout.Box(team);
                        GUILayout.EndHorizontal();

                        if (Event.current.type == EventType.Repaint
                            && GUILayoutUtility.GetLastRect().Contains(Event.current.mousePosition)
                            && Input.GetMouseButtonUp(1)
                            && IsLobbyOwner
                            && memberId != SteamUser.GetSteamID())
                        {
                            KickPrompt = memberId;
                        }
                    }
                    else
                    {
                        if (GUILayout.Button($"<color=red>KICK {name}</color>"))
                        {
                            ChatManager.instance.SendLobbyChat($"/kick {memberId}");
                            CurrentKickedMembers.Add(memberId);
                            foreach (var connection in IngameNetManager.instance.ServerConnections)
                            {
                                if (SteamNetworkingSockets.GetConnectionInfo(connection, out SteamNetConnectionInfo_t pInfo) && pInfo.m_identityRemote.GetSteamID() == memberId)
                                {
                                    SteamNetworkingSockets.CloseConnection(connection, 0, null, false);
                                }
                            }
                        }

                        if (Event.current.type == EventType.Repaint
                            && !GUILayoutUtility.GetLastRect().Contains(Event.current.mousePosition)
                            && Input.GetMouseButtonDown(0) || Input.GetMouseButton(1))
                            KickPrompt = CSteamID.Nil;
                    }
                }

                GUILayout.EndVertical();
                GUILayout.EndArea();

            }

            if (ModsToDownload.Count > 0)
            {
                GUILayout.BeginArea(new Rect(160f, 10f, 150f, 10000f), string.Empty);
                GUILayout.BeginVertical(lobbyStyle);

                int hasDownloaded = ServerMods.Count - ModsToDownload.Count;

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label("DOWNLOADING");
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label("MODS:");
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                GUILayout.Space(5f);

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label($"{hasDownloaded}/{ServerMods.Count}");
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();

                if (SteamUGC.GetItemDownloadInfo(new PublishedFileId_t(ModsToDownload[0].m_PublishedFileId), out ulong punBytesDownloaded, out ulong punBytesTotal))
                {
                    GUILayout.Space(5f);

                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    GUILayout.Label($"{Math.Round( punBytesDownloaded / Math.Pow(1024, 2), 2 )}MB/{Math.Round( punBytesTotal / Math.Pow(1024, 2), 2)}MB");
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();

                    GUILayout.Space(5f);

                    GUIStyle progressStyle = new GUIStyle();
                    progressStyle.normal.background = ProgressTexture;

                    GUILayout.BeginHorizontal();
                    GUILayout.BeginVertical(progressStyle);
                    GUILayout.Box(ProgressTexture);
                    GUILayout.EndVertical();
                    GUILayout.Space((float)(punBytesTotal - punBytesDownloaded) / punBytesTotal * 150f);
                    GUILayout.EndHorizontal();
                }

                GUILayout.Space(15f);

                if (GUILayout.Button("<color=red>CANCEL</color>"))
                {
                    if (InLobby)
                    {
                        SteamMatchmaking.LeaveLobby(ActualLobbyID);
                        LobbyDataReady = false;
                        InLobby = false;
                    }
                    ModsToDownload.Clear();
                }

                GUILayout.EndVertical();
                GUILayout.EndArea();
            }
        }
    }
}