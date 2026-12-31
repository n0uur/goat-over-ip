using System;
using System.Collections;
using System.Linq;
using GoatOverIP.Core.Session;
using HarmonyLib;
using Lamb.UI;
using UnityEngine;
using UnityEngine.SceneManagement;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=dlc: a guest without Woolhaven. It only ever pretends not to own it.
public sealed partial class CoopTrial
{
    private static bool _withoutWoolhaven;
    private string _keptBefore;

    private static void PretendWithoutWoolhaven()
    {
        _withoutWoolhaven = MP.Options.AutoRole == SessionRole.Client;
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(GameManager), nameof(GameManager.AuthenticateMajorDLC)),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(Without)));
    }

    private static void Without(ref bool __result) => __result &= !_withoutWoolhaven;

    private static bool Aside => (bool)AccessTools.Property(AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.Woolhaven"), "IsAside").GetValue(null);

    // One who owns it and one who does not: refused once Woolhaven has begun, welcome before that, and then nobody can begin it.
    private IEnumerator WoolhavenRules()
    {
        if (_host)
        {
            yield return new WaitUntil(() => MP.Runtime.Session.IsHost && DataManager.Instance != null && PlayerFarming.Location == FollowerLocation.Base);
            if (!GameManager.AuthenticateMajorDLC()) throw new Exception("This trial needs an account with Woolhaven");
            // From here on the guest is refused, so the owner is alone for this.
            DataManager.Instance.MetaData.ActivatedMajorDLC = true;
            UIDifficultySelectorOverlayController prompt = null;
            yield return Within(30f, () => (prompt = FindObjectOfType<UIDifficultySelectorOverlayController>()) != null && !prompt.IsShowing, "The new cult does not ask how hard it should be");
            yield return new WaitForSecondsRealtime(1f);
            AccessTools.Method(prompt.GetType(), "SelectDifficulty").Invoke(prompt, new object[] { 2 });
            yield return Within(30f, () => UIMenuBase.ActiveMenus.Count == 0 && !LetterBox.IsPlaying && !MP.Runtime.NativeSequencePlaying, "Not free after that question");
            if (MP.Runtime.Session.HasRemotePlayers) throw new Exception("The guest is already here");
            yield return UseShrineGifts();
            yield return LookAtMenus("alone");
            if (_offered != Everything) throw new Exception($"Alone the owner has {_offered}");
            _keptBefore = Kept();
            Mark("kept", _keptBefore);
            yield return new WaitForSecondsRealtime(3f);
            Mark("begun");
            yield return new WaitUntil(() => Partner("refused"));
            if (MP.Runtime.Session.HasRemotePlayers || !MP.Runtime.Session.IsHost) throw new Exception("The host does not go on hosting alone");
            if (!DataManager.Instance.MAJOR_DLC) throw new Exception("Refusing somebody switched Woolhaven off");
            DataManager.Instance.MetaData.ActivatedMajorDLC = false;
            Mark("notBegun");
        }
        else
        {
            yield return new WaitUntil(() => Partner("begun"));
            // Whatever the automatic start has tried so far.
            if (!MP.Runtime.Session.IsActive) MP.Runtime.StartClient(MP.Options.AutoIp, MP.Options.AutoPort);
            yield return Within(60f, () => !MP.Runtime.Session.IsActive && MP.Runtime.Session.StatusMessage != null && MP.Runtime.Session.StatusMessage.Contains("Woolhaven"), "Not refused");
            MP.Log.Info($"[trial] refused in '{SceneManager.GetActiveScene().name}': {MP.Runtime.Session.StatusMessage}");
            if (MP.Runtime.SaveSync.PendingWorldLoad || MP.Runtime.SaveSync.IsTemporaryCult || PlayerFarming.Location == FollowerLocation.Base) throw new Exception("The cult was loaded all the same");
            Mark("refused");
            yield return new WaitUntil(() => Partner("notBegun"));
            if (!MP.Runtime.Session.IsActive) MP.Runtime.StartClient(MP.Options.AutoIp, MP.Options.AutoPort);
        }
        yield return Meet();
        yield return new WaitForSecondsRealtime(4f);
        yield return Both("aside", $"{DataManager.Instance.MAJOR_DLC}:{Aside}");
        MP.Log.Info($"[trial] together without it: on here {DataManager.Instance.MAJOR_DLC}, aside {Aside}; there {ReadPartner("aside")}");
        if (DataManager.Instance.MAJOR_DLC || !Aside || ReadPartner("aside") != "False:True") throw new Exception("Woolhaven is not closed for both");
        // Neither the shrine nor the game's own look at the account opens it.
        DataManager.ActivateMajorDLC();
        Interaction_DLCShrine shrine = FindObjectsOfType<Interaction_DLCShrine>(true).FirstOrDefault();
        int offering = DataManager.Instance.YngyaOffering;
        MP.Log.Info($"[trial] shrine of Woolhaven here: {shrine != null}, offering {offering}");
        if (shrine != null) shrine.OnInteract(Local.state);
        yield return new WaitForSecondsRealtime(3f);
        if (DataManager.Instance.MAJOR_DLC || DataManager.Instance.YngyaOffering != offering || LetterBox.IsPlaying) throw new Exception("Woolhaven can be opened");
        yield return Both("stillClosed");
        // Only the base game for both, with everything that is already there.
        yield return LookAtMenus("together");
        if (_offered != Nothing) throw new Exception($"Together there is {_offered}");
        var rewards = DataManager.GetAvailableDecorations();
        var ours = rewards.Where(type => type.ToString().Contains("_DLC_")).ToList();
        MP.Log.Info($"[trial] {rewards.Count} decorations can be a reward, of Woolhaven: {string.Join(",", ours)}");
        if (rewards.Count == 0 || ours.Count > 0) throw new Exception("Its decorations can be found as a reward: " + string.Join(",", ours));
        if (!_host) _keptBefore = ReadPartner("kept");
        if (Kept() != _keptBefore) throw new Exception($"There is {Kept()} here, and the host came with {_keptBefore}");
        Shot("kept");
        yield return new WaitForSecondsRealtime(0.5f);
        yield return Both("lookedTogether");
        if (!_host)
        {
            // It would be back at once.
            AccessTools.Property(MP.Options.GetType(), "AutoStart").SetValue(MP.Options, false);
            MP.Runtime.Disconnect("Trial");
            Mark("left");
            yield break;
        }
        yield return new WaitUntil(() => Partner("left"));
        yield return Within(15f, () => !MP.Runtime.Session.HasRemotePlayers, "The guest never leaves");
        yield return new WaitForSecondsRealtime(1f);
        MP.Log.Info($"[trial] alone again: on {DataManager.Instance.MAJOR_DLC}, aside {Aside}");
        if (!DataManager.Instance.MAJOR_DLC || Aside) throw new Exception("The owner does not get Woolhaven back");
        yield return LookAtMenus("afterwards");
        if (_offered != Everything || Kept() != _keptBefore) throw new Exception($"Afterwards the owner has {_offered}; {Kept()}, and had {_keptBefore}");
    }
}
