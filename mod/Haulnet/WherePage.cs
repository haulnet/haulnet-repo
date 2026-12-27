using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Haulnet;

/// <summary>
/// The game's region page becomes "where to play" (ADR 0015) with two tabs: HAULNET (On my PC, Server by address,
/// a haulnet-server running on this PC, saved and recent servers, community servers from the registry) and
/// PHOTON CLOUD (the game's own region rows, untouched). Choosing a row sets the target for this game and
/// continues the game's own flow exactly like a region would (saves page for a private game, the Public game page
/// for a public one).
/// </summary>
/// <remarks>
/// Hooks (game code), all optional; without them the page is the unmodded one and the game plays through Photon:
/// <list type="bullet">
/// <item><c>MenuPageRegions.Start</c> prefix: clear the previous choice before the page connects to Photon;
/// postfix: add the tabs and rows. The page instantiates its region rows only after Photon answers, from
/// <c>transformStartPosition</c> downwards, 32 units apart, into the same parent; both tabs share that space and
/// the hidden tab's rows are inactive. Scrolling is <see cref="RegionScroll"/>'s part.</item>
/// <item><c>MenuPageRegions.PickRegion</c> prefix: Haulnet rows carry codes <c>haulnet:*</c>, handled here.</item>
/// <item><c>MenuTextInput.Update</c> postfix: Ctrl+V in our popups (the game's text field has no paste) and the
/// format hint in the empty address field (it has no placeholder either).</item>
/// </list>
/// The tab buttons are copies of the page's own "Back" button (<c>MenuButton</c> with the persistent
/// <c>ExitPage</c> listener). If it cannot be found, both lists are shown one under the other with section titles.
/// </remarks>
internal static class WherePage
{
    private const string CodePrefix = "haulnet:";
    private const string CodeMyPc = "haulnet:mypc";
    private const string CodeAddress = "haulnet:address";
    private const string CodeRow = "haulnet:row:";
    private const float RowStep = 32f;

    // Space between a row's name and its ping text, in the row's units (the prefab's row is 260 wide).
    private const float NamePingGap = 8f;

    private const float CheckTimeoutSeconds = 6f;

    // How long finished checks wait for the monitor's uptime before they are shown without it.
    private const float StabilityWaitSeconds = 2f;

    // Rows just moved: a click in this window may have been aimed at the row that was there before.
    private const float ReorderClickGuardSeconds = 0.5f;

    private static readonly Color PingGood = new(0.2f, 0.8f, 0.2f);
    private static readonly Color PingFair = new(0.8f, 0.8f, 0.2f);
    private static readonly Color PingPoor = new(0.8f, 0.4f, 0.2f);
    private static readonly Color PingBad = new(0.8f, 0.2f, 0.2f);
    private static readonly Color Grey = new(0.6f, 0.6f, 0.6f);

    // Game internals: MenuPageRegions.type (internal enum), MenuElementRegion.regionCode,
    // MenuTextInput.textCurrent / InputTextSet.
    // Null when a game update renamed them; Apply then leaves the hooks that use them off.
    private static readonly FieldInfo? PageTypeField = AccessTools.Field(typeof(MenuPageRegions), "type");
    private static readonly AccessTools.FieldRef<MenuElementRegion, string>? RegionCode =
        GameAccess.FieldRef<MenuElementRegion, string>("regionCode", "Haulnet cannot offer servers");
    private static readonly AccessTools.FieldRef<MenuTextInput, string>? TextCurrent =
        GameAccess.FieldRef<MenuTextInput, string>("textCurrent", "Ctrl+V and the address hint in Haulnet popups are off");
    private static readonly MethodInfo? InputTextSet = AccessTools.Method(typeof(MenuTextInput), "InputTextSet");

    private static readonly List<Row> Rows = new();
    private static readonly List<GameObject> HaulnetObjects = new();
    private static MenuPageRegions? _page;

    // Children of the list that existed before the page filled it (the inactive row template): never shown.
    private static readonly HashSet<Transform> Untouched = new();
    // Where the Haulnet rows start, relative to the rows' parent. Kept local, not in world space: the page slides
    // in from above when it opens, so a world position taken in Start is stale once the page has arrived, and rows
    // rebuilt later (a fresh server list) would land a page height above the visible list.
    private static Vector3 _contentStartLocal;
    private static Vector3 _listStartLocal;
    private static MenuButton? _tabHaulnet;
    private static MenuButton? _tabPhoton;
    private static bool _photonTab;
    private static int _photonRowsPlaced;
    private static MenuElementRegion? _addressRow;
    // The text field of the popup Haulnet has open (Ctrl+V, hint), and the hint drawn while it is empty.
    private static MenuTextInput? _popupInput;
    private static string? _popupHint;
    private static bool _popupRichText; // The field's own setting (off in the game's popup), restored after the hint.
    private const string HintAlpha = "<alpha=#66>";
    // Text typed last in this game session, working or not, so the player can fix a typo.
    private static string _draft = "";
    // Address the popup sent the player to; remembered as LastAddress only when its lobby opens.
    private static ServerAddress? _typedAddress;
    private static string _typedText = "";
    private static bool _continuing;
    private static bool _busy;

    // Position of each city in the last ranking of this game session: the next opening starts in that order.
    private static readonly Dictionary<string, int> LastCityRank = new(StringComparer.Ordinal);

    // The same for the saved and recent servers, by address.
    private static readonly Dictionary<string, int> LastKnownRank = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>False when the game's region page changed and Haulnet cannot offer its places to play.</summary>
    public static bool Available { get; private set; }

    public static void Apply(Harmony harmony)
    {
        var start = AccessTools.Method(typeof(MenuPageRegions), "Start");
        var pick = AccessTools.Method(typeof(MenuPageRegions), nameof(MenuPageRegions.PickRegion));
        if (start == null || pick == null || PageTypeField == null || RegionCode == null)
        {
            Plugin.Log.LogError("MenuPageRegions.Start/PickRegion/type or MenuElementRegion.regionCode not found (game update?); Haulnet cannot offer servers, the game plays through Photon Cloud.");
            return;
        }

        harmony.Patch(start,
            prefix: new HarmonyMethod(typeof(WherePage), nameof(BeforeRegionsStart)),
            postfix: new HarmonyMethod(typeof(WherePage), nameof(AfterRegionsStart)));
        harmony.Patch(pick, prefix: new HarmonyMethod(typeof(WherePage), nameof(BeforePickRegion)));
        Available = true;

        var update = AccessTools.Method(typeof(MenuTextInput), "Update");
        if (update != null && InputTextSet != null && TextCurrent != null)
        {
            harmony.Patch(update, postfix: new HarmonyMethod(typeof(WherePage), nameof(AfterTextInputUpdate)));
        }
        else
        {
            Plugin.Log.LogWarning("MenuTextInput.Update not found; Ctrl+V and the address hint in Haulnet popups are off.");
        }
    }

    // ---------- Building the page ----------

    private static void BeforeRegionsStart()
    {
        // Back on the region page: whatever was chosen before no longer applies. Runs before the page's own
        // Photon connect, which must go to Photon Cloud to list the real regions.
        Session.ChooseCloud();
    }

    private static void AfterRegionsStart(MenuPageRegions __instance)
    {
        try
        {
            Setup(__instance);
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"Could not add Haulnet to the region page: {e}");
        }
    }

    private static bool IsHostFlow(MenuPageRegions page) => Convert.ToInt32(PageTypeField!.GetValue(page)) == 0;

    private static void Setup(MenuPageRegions page)
    {
        _page = page;
        _tabHaulnet = null;
        _tabPhoton = null;
        _busy = false;

        var start = page.transformStartPosition;
        var parent = start.parent;
        var tabPos = start.position;
        Untouched.Clear();
        foreach (Transform child in parent)
        {
            Untouched.Add(child);
        }

        var contentStart = tabPos - new Vector3(0f, RowStep, 0f);
        _contentStartLocal = parent.InverseTransformPoint(contentStart);
        _listStartLocal = parent.InverseTransformPoint(tabPos);

        _photonRowsPlaced = 0;
        // Ours must scroll before Photon answered.
        RegionScroll.Attach(page.menuScrollBox);

        var tabsMade = MakeTabs(page, parent, tabPos);
        if (tabsMade)
        {
            // Both lists start under the tab buttons; the game places its rows from the start position.
            start.position = contentStart;
            if (page.loadingGraphics != null)
            {
                page.loadingGraphics.transform.position -= new Vector3(0f, RowStep, 0f);
            }

            BuildHaulnetRows(page, sectionTitles: false);
            ShowTab(Plugin.Settings.LastTabPhoton, save: false);
        }
        else
        {
            // Fallback without tab buttons: Haulnet rows with section titles above the Photon rows.
            BuildHaulnetRows(page, sectionTitles: true);
        }

        // The page reveals its list only after Photon answered; ours must be usable before that.
        if (page.scrollCanvasGroup != null)
        {
            page.scrollCanvasGroup.alpha = 1f;
        }

        Plugin.Runner.StartCoroutine(WatchPhotonRows(page, tabsMade));
        Plugin.Runner.StartCoroutine(Registry.Refresh(changed =>
        {
            if (changed && _page == page && page != null)
            {
                BuildHaulnetRows(page, sectionTitles: !tabsMade);
                if (tabsMade)
                {
                    ShowTab(_photonTab, save: false);
                }
                else
                {
                    _photonRowsPlaced = 0; // Our list may have grown or shrunk: the Photon rows start elsewhere.
                    PlacePhotonRows(page);
                }
            }
        }));
    }

    /// <summary>(Re)creates the Haulnet rows. Called again when a fresh server list arrives.</summary>
    private static void BuildHaulnetRows(MenuPageRegions page, bool sectionTitles)
    {
        foreach (var obj in HaulnetObjects.Where(o => o != null))
        {
            Object.Destroy(obj);
        }

        HaulnetObjects.Clear();
        Rows.Clear();
        _addressRow = null;

        var parent = page.transformStartPosition.parent;
        // Without tabs the page's own start position is moved below our rows after the first build, so a rebuild
        // starts from the original list start, not from it.
        var pos = parent.TransformPoint(sectionTitles ? _listStartLocal : _contentStartLocal);
        var titlePos = pos;
        if (sectionTitles)
        {
            pos.y -= RowStep;
        }

        // The player's own places come first and the public cities, which can be a long list, last: nobody should
        // scroll past every city to type an address or reach their own server. Ranking by ping only swaps places
        // among the saved and recent rows and among the city rows (Reorder), so it is unaffected.
        var elements = new List<MenuElementRegion>();
        if (IsHostFlow(page))
        {
            elements.Add(AddRow(page, parent, ref pos, CodeMyPc, Text.RowOnMyPc, $"UDP {Plugin.Settings.HostPort}", Grey));
        }

        _addressRow = AddRow(page, parent, ref pos, CodeAddress, Text.RowByAddress, "", Grey);
        elements.Add(_addressRow);

        // A haulnet-server running on this PC (its status endpoint answers on loopback).
        var loopback = ServerAddress.FromIp(System.Net.IPAddress.Loopback, 0);
        var local = LocalServer();
        if (local != null)
        {
            var row = new Row(Text.RowThisPc(local.Name), loopback, null) { SavedName = local.Name, KeepName = true };
            row.Status = local;
            row.Element = AddRow(page, parent, ref pos, CodeRow + Rows.Count, row.Name, "", Grey);
            Rows.Add(row);
            elements.Add(row.Element);
            ShowStatus(row);
        }

        var registryAddresses = Registry.Cities.SelectMany(c => c.Servers).Select(s => s.Address).ToList();
        var knownServers = KnownServers.All()
            .Select((known, index) => (known, index))
            .OrderBy(x => LastKnownRank.TryGetValue(RankKey(x.known.Address), out var rank) ? rank : int.MaxValue)
            .ThenBy(x => x.index)
            .Select(x => x.known);
        foreach (var known in knownServers)
        {
            if (registryAddresses.Any(a => a.SameAs(known.Address)) || (local != null && known.Address.SameAs(loopback)))
            {
                continue; // Already listed as a community server or as this PC's server.
            }

            var row = new Row(known.Display, known.Address, null) { SavedName = known.Name };
            row.Element = AddRow(page, parent, ref pos, CodeRow + Rows.Count, known.Display, Text.Checking, Grey);
            row.Place = ((RectTransform)row.Element.transform).anchoredPosition;
            Rows.Add(row);
            elements.Add(row.Element);
        }

        var cities = Registry.Cities
            .Select((city, index) => (city, index))
            .OrderBy(x => LastCityRank.TryGetValue(x.city.Id, out var rank) ? rank : int.MaxValue)
            .ThenBy(x => x.index)
            .Select(x => x.city);
        foreach (var city in cities)
        {
            var row = new Row(city.DisplayName, null, city);
            row.Element = AddRow(page, parent, ref pos, CodeRow + Rows.Count, city.DisplayName, Text.Checking, Grey);
            row.Place = ((RectTransform)row.Element.transform).anchoredPosition;
            Rows.Add(row);
            elements.Add(row.Element);
        }

        if (sectionTitles)
        {
            var template = elements[0];
            AddLabel(template.textName, parent, template.transform.position, titlePos, Text.SectionHaulnet);
            AddLabel(template.textName, parent, template.transform.position, pos, Text.SectionPhoton);
            pos.y -= RowStep;
            var shift = page.transformStartPosition.position.y - pos.y;
            page.transformStartPosition.position = pos;
            if (page.loadingGraphics != null)
            {
                page.loadingGraphics.transform.position -= new Vector3(0f, shift, 0f);
            }
        }

        Plugin.Runner.StartCoroutine(Registry.RefreshStability());
        Plugin.Runner.StartCoroutine(CheckRows(Rows.Where(r => r.Status == null).ToList(), IsHostFlow(page)));
        Plugin.Log.LogInfo($"Region page: {elements.Count} Haulnet row(s): {Registry.Cities.Count} city(ies), {(local != null ? "a" : "no")} local haulnet-server.");
    }

    private static ServerStatus? LocalServer()
    {
        try
        {
            var check = ServerCheck.RunAsync(ServerAddress.FromIp(System.Net.IPAddress.Loopback, 0));
            // Loopback answers or refuses at once; do not hold the menu for long either way.
            if (check.Wait(TimeSpan.FromMilliseconds(600)) && check.Result.HasStatus)
            {
                return check.Result;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogDebug($"Local status check failed: {e.Message}");
        }

        return null;
    }

    private static MenuElementRegion AddRow(MenuPageRegions page, Transform parent, ref Vector3 pos, string code, string name, string hint, Color hintColor)
    {
        var element = Object.Instantiate(page.regionPrefab, pos, Quaternion.identity, parent).GetComponent<MenuElementRegion>();
        element.textName.richText = false;
        element.textName.text = name;
        element.textName.isRightToLeftText = false;
        element.textName.alignment = TextAlignmentOptions.MidlineLeft;
        element.textName.color = Color.white;
        element.textPing.richText = false;
        element.textPing.text = hint;
        element.textPing.alignment = TextAlignmentOptions.MidlineRight;
        element.textPing.color = hintColor;
        KeepNameLeftOfPing(element, hint);
        element.parentPage = page;
        RegionCode!(element) = code;
        HaulnetObjects.Add(element.gameObject);
        pos.y -= RowStep;
        return element;
    }

    /// <summary>
    /// In the game's row prefab the name and the ping text cover the same width; the game's region names are short
    /// enough to stay clear of the ping, ours are not (haulnet-repo #42). A right margin as wide as the widest hint the
    /// row can show keeps the name left of it, so the prefab's auto-sizing and wrapping shrink a long name instead.
    /// Fixed per row, so the name does not change size when the hint changes.
    /// </summary>
    private static void KeepNameLeftOfPing(MenuElementRegion element, string hint)
    {
        try
        {
            var ping = element.textPing;
            var widest = new[] { hint, Text.Checking, Text.HintUpdating, Text.HintFull, Text.Ping(">999") }
                .Where(s => s.Length > 0)
                .Max(s => ping.GetPreferredValues(s).x);
            var name = element.textName;
            var reserve = Mathf.Min(widest + NamePingGap, name.rectTransform.rect.width / 2f);
            name.margin = new Vector4(name.margin.x, name.margin.y, reserve, name.margin.w);
            name.overflowMode = TextOverflowModes.Ellipsis; // Cut text shows that it was cut.
        }
        catch (Exception e)
        {
            // TextMeshPro changed: the row works as before, a long name may overlap the ping.
            Plugin.Log.LogDebug($"Row name width not limited: {e.Message}");
        }
    }

    /// <summary>A section title: a plain copy of a row's name text, not selectable.</summary>
    private static void AddLabel(TextMeshProUGUI template, Transform parent, Vector3 templateRowPos, Vector3 rowPos, string text)
    {
        var label = Object.Instantiate(template.gameObject, template.transform.parent, worldPositionStays: true);
        label.name = "Haulnet.Section";
        foreach (var component in label.GetComponents<Component>())
        {
            if (component is not Transform && component is not TextMeshProUGUI && component is not CanvasRenderer)
            {
                Object.Destroy(component);
            }
        }

        // Re-parent next to the rows so it does not move with one row's hover animation.
        label.transform.SetParent(parent, worldPositionStays: true);
        label.transform.position = template.transform.position + (rowPos - templateRowPos);
        var tmp = label.GetComponent<TextMeshProUGUI>();
        tmp.richText = false;
        tmp.text = text;
        tmp.color = Popups.Accent;
        tmp.fontSize = template.fontSize * 0.8f;
        tmp.raycastTarget = false;
        HaulnetObjects.Add(label);
    }

    // ---------- Tabs ----------

    /// <summary>Two copies of the page's "Back" button, side by side at the top of the list.</summary>
    private static bool MakeTabs(MenuPageRegions page, Transform parent, Vector3 pos)
    {
        try
        {
            var back = page.GetComponentsInChildren<MenuButton>(true).FirstOrDefault(IsBackButton);
            if (back == null)
            {
                Plugin.Log.LogWarning("Region page: Back button not found; showing Haulnet rows without tabs.");
                return false;
            }

            _tabHaulnet = CloneButton(back, parent, pos, Text.SectionHaulnet, () => ShowTab(false, save: true));

            // The second tab starts where the first one's text ends, plus a gap.
            var width = ((RectTransform)_tabHaulnet.transform).rect.width * _tabHaulnet.transform.lossyScale.x;
            var gap = RowStep * _tabHaulnet.transform.lossyScale.x;
            _tabPhoton = CloneButton(back, parent, pos + new Vector3(width + gap, 0f, 0f), Text.SectionPhoton, () => ShowTab(true, save: true));
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"Region page: could not make tabs ({e.Message}); showing Haulnet rows without tabs.");
            return false;
        }
    }

    private static bool IsBackButton(MenuButton button)
    {
        var ui = button.GetComponent<Button>();
        if (ui == null)
        {
            return false;
        }

        for (var i = 0; i < ui.onClick.GetPersistentEventCount(); i++)
        {
            if (ui.onClick.GetPersistentMethodName(i) == nameof(MenuPageRegions.ExitPage))
            {
                return true;
            }
        }

        return false;
    }

    private static MenuButton CloneButton(MenuButton template, Transform parent, Vector3 position, string text, Action onClick)
    {
        // Clone while the template is inactive, so the copy's Awake runs after we set text and position.
        var wasActive = template.gameObject.activeSelf;
        template.gameObject.SetActive(false);
        var copy = Object.Instantiate(template.gameObject, parent, worldPositionStays: true);
        template.gameObject.SetActive(wasActive);

        copy.name = "Haulnet.Tab " + text;
        copy.transform.position = position;
        // The game's LocalizationChangedEvent writes the localized "Back" into the text on Start; ours is fixed.
        foreach (var localizer in copy.GetComponentsInChildren<LocalizationChangedEvent>(true))
        {
            Object.DestroyImmediate(localizer);
        }

        var button = copy.GetComponent<MenuButton>();
        button.buttonTextString = text;
        button.customColors = true;
        var ui = copy.GetComponent<Button>();
        ui.onClick = new Button.ButtonClickedEvent();
        ui.onClick.AddListener(() => onClick());
        copy.SetActive(true);
        return button;
    }

    private static void ShowTab(bool photon, bool save)
    {
        _photonTab = photon;
        if (save)
        {
            Plugin.Settings.LastTabPhoton = photon;
        }

        foreach (var obj in HaulnetObjects.Where(o => o != null))
        {
            obj.SetActive(!photon);
        }

        StyleTab(_tabHaulnet, !photon);
        StyleTab(_tabPhoton, photon);
        ApplyPhotonVisibility();
        RegionScroll.Recalculate(toTop: save);
    }

    private static void StyleTab(MenuButton? tab, bool selected)
    {
        if (tab == null)
        {
            return;
        }

        tab.colorNormal = selected ? Popups.Accent : Color.gray;
        tab.colorHover = selected ? Popups.Accent : Color.white;
        tab.colorClick = Popups.Accent;
    }

    /// <summary>The game adds its region rows later, one by one: put each in its place and on the Photon tab only.</summary>
    private static IEnumerator WatchPhotonRows(MenuPageRegions page, bool tabs)
    {
        var lastCount = -1;
        while (page != null && _page == page)
        {
            var count = page.transformStartPosition.parent.childCount;
            if (count != lastCount)
            {
                lastCount = count;
                PlacePhotonRows(page);
                if (tabs)
                {
                    ApplyPhotonVisibility();
                }

                RegionScroll.Recalculate();
            }

            yield return null;
        }
    }

    /// <summary>
    /// <c>MenuPageRegions.GetRegions</c> reads the list's start position once, in world space, and counts down from it
    /// for every row. In the unmodded game the list cannot move meanwhile; here the player may scroll it, and the rows
    /// ended up on top of each other or with gaps (haulnet-repo #68). So each new row gets the place the game means,
    /// relative to the list.
    /// </summary>
    private static void PlacePhotonRows(MenuPageRegions page)
    {
        var start = page.transformStartPosition;
        var step = start.parent.InverseTransformVector(new Vector3(0f, RowStep, 0f));
        var index = 0;
        foreach (Transform child in start.parent)
        {
            if (!IsPhotonRow(child))
            {
                continue;
            }

            if (index >= _photonRowsPlaced)
            {
                child.localPosition = start.localPosition - step * index;
                // A row that has already started springs to the place it read then (see Reorder).
                var animations = child.GetComponent<MenuElementAnimations>();
                if (animations != null)
                {
                    animations.UIAniNewInitialPosition(((RectTransform)child).anchoredPosition);
                }
            }

            index++;
        }

        _photonRowsPlaced = index;
    }

    /// <summary>A region row made by the game, not the list's template and not one of ours.</summary>
    private static bool IsPhotonRow(Transform child) =>
        !Untouched.Contains(child) && child.GetComponent<MenuElementRegion>() is { } region
        && !(RegionCode!(region) ?? "").StartsWith(CodePrefix, StringComparison.Ordinal);

    private static void ApplyPhotonVisibility()
    {
        var page = _page;
        if (page == null)
        {
            return;
        }

        foreach (Transform child in page.transformStartPosition.parent)
        {
            if (IsPhotonRow(child))
            {
                child.gameObject.SetActive(_photonTab);
            }
        }

        if (page.loadingGraphics != null && page.loadingGraphics.gameObject.activeSelf != _photonTab && !LoadingFinished(page))
        {
            page.loadingGraphics.gameObject.SetActive(_photonTab);
        }
    }

    // The page's coroutine fades its list in once Photon answered (alpha goes up); until then loading is shown.
    private static bool LoadingFinished(MenuPageRegions page) =>
        page.transformStartPosition.parent.Cast<Transform>().Any(IsPhotonRow);

    // ---------- Checking servers ----------

    /// <summary>Fills in ping, name and load as the checks finish; picks the server of each city.</summary>
    private static IEnumerator CheckRows(List<Row> rows, bool hostFlow)
    {
        foreach (var row in rows)
        {
            row.Checks = row.City != null
                ? row.City.Servers.Select(s => ServerCheck.RunAsync(s.Address, s.StatusPort)).ToList()
                : new List<Task<ServerStatus>> { ServerCheck.RunAsync(row.Address!.Value) };
        }

        var started = Time.realtimeSinceStartup;
        var deadline = started + CheckTimeoutSeconds;
        while (rows.Any(r => !r.Shown) && Time.realtimeSinceStartup < deadline)
        {
            // A city's choice depends on the monitor's uptime; wait for it a little so a shown choice stays.
            var stabilityReady = Registry.StabilitySettled || Time.realtimeSinceStartup >= started + StabilityWaitSeconds;
            foreach (var row in rows.Where(r => !r.Shown && r.Checks!.All(c => c.IsCompleted) && (r.City == null || stabilityReady)))
            {
                row.Shown = true;
                if (row.Element == null)
                {
                    continue; // Page closed or rows rebuilt.
                }

                if (row.City != null)
                {
                    PickCityServer(row, hostFlow);
                }
                else
                {
                    row.Status = row.Checks![0].IsFaulted ? null : row.Checks[0].Result;
                }

                ShowStatus(row);
            }

            yield return null;
        }

        foreach (var row in rows.Where(r => !r.Shown && r.Element != null))
        {
            row.Shown = true;
            if (row.City != null)
            {
                PickCityServer(row, hostFlow);
                ShowStatus(row);
            }
            else
            {
                row.Element.textPing.text = Text.NoPing;
                row.Element.textPing.color = Grey;
            }
        }

        var servers = rows.Sum(r => r.Checks!.Count);
        var answered = rows.Sum(r => r.Checks!.Count(c => c.IsCompleted && !c.IsFaulted && c.Result.HasStatus));
        Plugin.Log.LogInfo($"Region page: {servers} server check(s) in {(Time.realtimeSinceStartup - started) * 1000:F0} ms, {answered} answered.");
        try
        {
            var moved = ReorderKnown(rows);
            moved |= ReorderCities(rows);
            if (moved)
            {
                RegionScroll.Recalculate();
            }
        }
        catch (Exception e)
        {
            // Game internals (MenuElementAnimations) changed: the rows keep the list's order and still work.
            Plugin.Log.LogError($"Region page: could not order the servers ({e.Message}); they stay in the list's order.");
        }
    }

    /// <summary>
    /// Moves the city rows into ranking order once every city has its result (ADR 0024). The rows trade places;
    /// their codes stay, so a click still reaches the right city.
    /// </summary>
    private static bool ReorderCities(List<Row> rows)
    {
        var cityRows = rows.Where(r => r.City != null).ToList();
        var order = ServerRanking.OrderCities(cityRows.Select(r => (r.Outcome, r.Score)).ToList());
        if (!Reorder(cityRows, order, LastCityRank, r => r.City!.Id))
        {
            return false;
        }

        Plugin.Log.LogInfo("Region page: cities ranked " + string.Join(", ", order.Select(i => cityRows[i].City!.Id)) + ".");
        return true;
    }

    /// <summary>Puts the saved and recent servers in order of ping, those that cannot be joined last (ADR 0037).</summary>
    private static bool ReorderKnown(List<Row> rows)
    {
        // "This PC" is not among the checked rows: its status is known before it is added.
        var knownRows = rows.Where(r => r.City == null).ToList();
        var order = ServerRanking.OrderKnown(knownRows.Select(r => r.Status).ToList());
        if (!Reorder(knownRows, order, LastKnownRank, r => RankKey(r.Address!.Value)))
        {
            return false;
        }

        Plugin.Log.LogInfo("Region page: saved and recent servers ranked " + string.Join(", ", order.Select(i => knownRows[i].Address!.Value.Display)) + ".");
        return true;
    }

    private static string RankKey(ServerAddress address) => $"{address.Host}|{address.EffectivePort}";

    /// <summary>
    /// Hands the rows' places out in the new order and remembers it for the next opening. False when nothing moved.
    /// </summary>
    private static bool Reorder(List<Row> rows, List<int> order, Dictionary<string, int> lastRank, Func<Row, string> key)
    {
        if (rows.Any(r => r.Element == null))
        {
            return false; // Page closed or rows rebuilt meanwhile.
        }

        lastRank.Clear();
        for (var rank = 0; rank < order.Count; rank++)
        {
            lastRank[key(rows[order[rank]])] = rank;
        }

        if (order.Select((rowIndex, rank) => rowIndex == rank).All(same => same))
        {
            return false;
        }

        // The rows were placed top to bottom in this order; hand those places out in the new order. A row's
        // MenuElementAnimations springs it to the place it read in its Start, so the new place is set on the row
        // (for a row whose Start has not run yet: hidden tab) and given to the game's UIAniNewInitialPosition (for a
        // row already started, which then slides there).
        var places = rows.Select(r => r.Place).ToList();
        for (var rank = 0; rank < order.Count; rank++)
        {
            var row = rows[order[rank]];
            row.Place = places[rank];
            row.MovedAt = Time.realtimeSinceStartup;
            ((RectTransform)row.Element.transform).anchoredPosition = row.Place;
            var animations = row.Element.GetComponent<MenuElementAnimations>();
            if (animations != null)
            {
                animations.UIAniNewInitialPosition(row.Place);
            }
        }

        return true;
    }

    /// <summary>
    /// A city may have several servers. Usable: status endpoint answers, accepts new games, runs a LuxonServer
    /// version the list marks compatible. Private games go to the least loaded of the closest servers; public
    /// games go to the busiest one, so public players of a city meet on one server.
    /// </summary>
    private static void PickCityServer(Row row, bool hostFlow)
    {
        var compatible = Registry.CompatibleLuxon;
        var checks = row.City!.Servers
            .Select((server, i) => (server, status: row.Checks![i].IsCompleted && !row.Checks[i].IsFaulted ? row.Checks[i].Result : null))
            .ToList();
        var usable = checks
            .Where(x => x.status is { HasStatus: true, Accepting: true, GamePortClosed: false }
                        && (compatible.Count == 0 || compatible.Contains(x.status.Luxon)))
            .ToList();

        if (usable.Count == 0)
        {
            row.Chosen = null;
            row.Status = null;
            // Only when every server says so: one that is down or incompatible keeps the general explanation.
            row.Updating = checks.All(x => x.status is { Updating: true });
            row.Outcome = row.Updating ? CityOutcome.Updating : CityOutcome.None;
            Plugin.Log.LogInfo($"{row.City.DisplayName}: no usable server{(row.Updating ? " (all updating)" : "")}.");
            return;
        }

        row.Updating = false;

        var ranked = usable.Select(x => new RankedServer(x.status!.PingMs, Registry.PenaltyOf(x.server.Id), x.status.Players)).ToList();
        var index = ServerRanking.Choose(ranked, hostFlow);
        var chosen = usable[index];
        row.Chosen = chosen.server;
        row.Status = chosen.status;
        row.Outcome = CityOutcome.Usable;
        row.Score = ranked[index].Score;
        Plugin.Log.LogInfo($"{row.City.DisplayName}: {usable.Count} usable server(s), chose {chosen.server.Id} ({chosen.status!.Players} players, {chosen.status.PingMs} ms{(chosen.status.PingFromAnswer ? " from the status answer" : "")}, stability penalty {ranked[index].PenaltyMs} ms).");
    }

    private static void ShowStatus(Row row)
    {
        var status = row.Status;
        var ping = row.Element.textPing;
        if (row.City != null && row.Updating)
        {
            ping.text = Text.HintUpdating;
            ping.color = PingBad;
            return;
        }

        if (status == null || !status.Resolved)
        {
            ping.text = Text.NoPing;
            ping.color = PingBad;
            return;
        }

        if (row.City == null && !row.KeepName && row.SavedName.Length == 0 && status.Name.Length > 0 && row.Address.HasValue)
        {
            row.Element.textName.text = new KnownServer(row.Address.Value, status.Name, false).Display;
        }

        if (status.GamePortClosed)
        {
            ping.text = Text.NoPing; // The machine answers, the game server does not run: no ping to show.
            ping.color = PingBad;
            return;
        }

        if (status.HasStatus && !status.Accepting)
        {
            ping.text = status.Updating ? Text.HintUpdating : Text.HintFull;
            ping.color = PingBad;
            return;
        }

        if (!status.HasStatus)
        {
            // Only the machine answered: without the status endpoint a stopped server looks the same as a running
            // plain LuxonServer (the game port gives no answer either way), and the machine's ping says nothing about
            // the game server. A grey dash: unconfirmed, unlike the red dash of a server known not to run (#47).
            ping.text = Text.NoPing;
            ping.color = Grey;
            return;
        }

        SetPing(ping, status.PingMs);
    }

    /// <summary>Same thresholds and colours as the game's region rows.</summary>
    private static void SetPing(TextMeshProUGUI text, int ms)
    {
        if (ms < 0)
        {
            text.text = Text.NoPing;
            text.color = Grey;
        }
        else if (ms > 999)
        {
            text.text = Text.Ping(">999");
            text.color = PingBad;
        }
        else
        {
            text.text = Text.Ping(ms.ToString(System.Globalization.CultureInfo.InvariantCulture));
            text.color = ms < 50 ? PingGood : ms < 100 ? PingFair : PingPoor;
        }
    }

    // ---------- Choosing a row ----------

    private static bool BeforePickRegion(MenuPageRegions __instance, string _region)
    {
        if (_continuing)
        {
            return true; // Our own call below: let the game continue with the region code.
        }

        if (_region == null || !_region.StartsWith(CodePrefix, StringComparison.Ordinal))
        {
            Session.ChooseCloud(); // A Photon region: play through Photon Cloud.
            return true;
        }

        if (_busy)
        {
            return false;
        }

        try
        {
            Pick(__instance, _region);
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"Could not handle the Haulnet row '{_region}': {e}");
        }

        return false;
    }

    private static void Pick(MenuPageRegions page, string code)
    {
        if (code == CodeMyPc)
        {
            OpenPortPopup(page);
            return;
        }

        if (code == CodeAddress)
        {
            OpenAddressPopup(page);
            return;
        }

        if (!code.StartsWith(CodeRow, StringComparison.Ordinal)
            || !int.TryParse(code.Substring(CodeRow.Length), out var index) || index < 0 || index >= Rows.Count)
        {
            return;
        }

        var row = Rows[index];
        if (Time.realtimeSinceStartup - row.MovedAt < ReorderClickGuardSeconds)
        {
            return; // The rows just moved under the pointer.
        }

        if (row.City != null)
        {
            if (!row.Shown)
            {
                return; // Still checking its servers.
            }

            if (row.Chosen == null)
            {
                if (row.Updating)
                {
                    Popups.ShowNow(Text.UpdatingHeader, Text.UpdatingBody(row.City.DisplayName));
                }
                else
                {
                    Popups.ShowNow(Text.NoServerHeader, Text.NoServerBody(row.City.DisplayName));
                }

                return;
            }

            // The list's name wins: its operator chose it and the player clicked it. The server's own name only
            // fills in when the list gives none (haulnet-repo #43).
            var cityServerName = row.Chosen.DisplayName.Length > 0 ? row.Chosen.DisplayName : row.Status?.Name ?? "";
            Session.ChooseServer(row.Chosen.Address, cityServerName);
            Continue(page);
            return;
        }

        if (row.Status == null && !row.Shown)
        {
            return; // Still checking: a click now would skip what the check finds.
        }

        if (row.Status is { GamePortClosed: true })
        {
            ShowNotRunning(row.Address!.Value);
            return;
        }

        if (row.Status is { HasStatus: true, Accepting: false })
        {
            ShowNotAccepting(row.Status, row.Address!.Value.Display);
            return;
        }

        var name = row.SavedName.Length > 0 ? row.SavedName : row.Status?.Name ?? "";
        Session.ChooseServer(row.Address!.Value, name);
        Continue(page);
    }

    /// <summary>Caught before the saves page: the game would only end in "Disconnected: Exception" after them.</summary>
    private static void ShowNotRunning(ServerAddress address) =>
        Popups.ShowNow(Text.NotRunningHeader, Text.NotRunningBody(address.Display, address.EffectivePort));

    /// <summary>A server that is about to update reads like an outage under the "full" message, so it gets its own.</summary>
    private static void ShowNotAccepting(ServerStatus status, string server)
    {
        if (status.Updating)
        {
            Popups.ShowNow(Text.UpdatingHeader, Text.UpdatingBody(server));
        }
        else
        {
            Popups.ShowNow(Text.FullHeader, Text.FullBody(server));
        }
    }

    /// <summary>
    /// "On my PC" works like Minecraft's "Open to LAN": the player sets the port (last one prefilled), the game
    /// takes that port and the next two, and the lobby shows them. How friends reach it is the player's business.
    /// </summary>
    private static void OpenPortPopup(MenuPageRegions page)
    {
        MenuManager.instance.PagePopUpTextInput(
            Text.PortHeader, null, Popups.Accent,
            Text.PortBody, null,
            Plugin.Settings.HostPort.ToString(), Text.Create, null,
            upperOnly: false, maxLength: 5, allowEmpty: false,
            text => OnPortEntered(page, text), ForgetPopupInput);
        TrackPopupInput(null);
        LocalizePopupBack(page);
    }

    private static void OnPortEntered(MenuPageRegions page, string text)
    {
        ForgetPopupInput();
        text = (text ?? "").Trim();
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port)
            || port < 1024 || port > 65533)
        {
            Popups.ShowNow(Text.PortInvalidHeader, Text.PortInvalidBody(text));
            return;
        }

        Plugin.Settings.HostPort = port;
        HostOnMyPc(page, port);
    }

    private static void HostOnMyPc(MenuPageRegions page, int port)
    {
        if (page == null)
        {
            return;
        }

        Session.ChooseOnMyPc(port);
        if (Plugin.Server.State == ServerState.Failed)
        {
            Popups.ShowNow(Text.ServerFailedHeader, Text.ServerFailedBody(Plugin.Server.Error));
            Session.ChooseCloud();
            return;
        }

        Continue(page);
    }

    /// <summary>
    /// Continue the game's own flow as if a region was picked: <c>PickRegion</c> sets the region and opens the saves
    /// page (private game) or the Public game page. Haulnet servers advertise one region, Photon code "eu"
    /// (<see cref="HostServer.RegionCode"/>); the code is never shown.
    /// </summary>
    private static void Continue(MenuPageRegions page)
    {
        _continuing = true;
        try
        {
            _page = null; // Stop the tab keeper; the page closes now.
            page.PickRegion(HostServer.RegionCode);
            MenuManager.instance.MenuEffectClick(MenuManager.MenuClickEffectType.Confirm, null, 1f, 1f);
        }
        finally
        {
            _continuing = false;
        }
    }

    // ---------- Server by address ----------

    /// <summary>
    /// Like Minecraft's "Direct Connection": the field holds the text typed earlier in this game session, otherwise
    /// the last address that worked (<see cref="LobbyOpened"/>). The game's field has no placeholder, so a dimmed
    /// example of the format is drawn while it is empty.
    /// </summary>
    private static void OpenAddressPopup(MenuPageRegions page)
    {
        var initial = _draft.Length > 0 ? _draft : Plugin.Settings.LastAddress;
        MenuManager.instance.PagePopUpTextInput(
            Text.AddressHeader, null, Popups.Accent,
            Text.AddressBody, null,
            initial, Text.Connect, null,
            upperOnly: false, maxLength: 100, allowEmpty: false,
            text => OnAddressEntered(page, text), ForgetPopupInput);
        TrackPopupInput(Text.AddressHint);
        LocalizePopupBack(page);
    }

    private static void TrackPopupInput(string? hint)
    {
        _popupInput = MenuPagePopUpTextInput.instance != null ? MenuPagePopUpTextInput.instance.menuTextInput : null;
        _popupHint = hint;
        _popupRichText = _popupInput != null && _popupInput.textMain != null && _popupInput.textMain.richText;
    }

    /// <summary>The popup closed: the game's own text popups must get neither our paste nor our hint.</summary>
    private static void ForgetPopupInput()
    {
        if (_popupInput != null)
        {
            HideHint(_popupInput);
        }

        _popupInput = null;
        _popupHint = null;
    }

    /// <summary>
    /// The game's text-input popup (<c>MenuPagePopUpTextInput.backButton</c>) has a fixed English "Back" without a
    /// <c>LocalizationChangedEvent</c>, and <c>MenuManager.PagePopUpTextInput</c> takes no text for it. Our popups
    /// open from the region page, whose own Back button carries the game's localized string (asset
    /// <c>REGIONS.BACK</c>); reuse it so the label follows the game's language. The popup is modal, so the language
    /// cannot change while it is open. The game's own popups (Search, Create New, Rename) are left as they are.
    /// </summary>
    private static void LocalizePopupBack(MenuPageRegions page)
    {
        try
        {
            var popup = MenuPagePopUpTextInput.instance;
            var back = popup != null ? popup.backButton : null;
            var label = back != null ? back.GetComponentInChildren<TextMeshProUGUI>(true) : null;
            if (back == null || label == null)
            {
                Plugin.Log.LogWarning("Text popup: Back button not found; its label stays as the game set it.");
                return;
            }

            var text = GameBackText(page, out var rightToLeft);
            if (text == null)
            {
                Plugin.Log.LogWarning("Text popup: the game's localized \"Back\" was not found; using Haulnet's own.");
                text = Text.Back;
                rightToLeft = false;
            }

            back.buttonTextString = text;
            label.text = text;
            label.isRightToLeftText = rightToLeft;
            back.ResizeToText(); // What the game's LocalizationChangedEvent does after setting the text.
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"Text popup: could not label the Back button ({e.Message}).");
        }

        WarnIfTitleWraps();
    }

    /// <summary>
    /// The popup's visible title (its body text, one line at a large font) runs into the input field when it wraps.
    /// Translations have length limits in en.tsv; this logs the cases the limits did not catch.
    /// </summary>
    private static void WarnIfTitleWraps()
    {
        try
        {
            var title = MenuPagePopUpTextInput.instance != null ? MenuPagePopUpTextInput.instance.bodyTextMesh : null;
            if (title == null)
            {
                return;
            }

            title.ForceMeshUpdate();
            if (title.textInfo.lineCount > 1)
            {
                Plugin.Log.LogWarning(
                    $"Text popup: title \"{title.text}\" takes {title.textInfo.lineCount} lines in {LocalizationSettingsCode()}; shorten the translation.");
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"Text popup: could not measure the title ({e.Message}).");
        }
    }

    private static string LocalizationSettingsCode() =>
        UnityEngine.Localization.Settings.LocalizationSettings.SelectedLocale?.Identifier.Code ?? "?";

    private static string? GameBackText(MenuPageRegions page, out bool rightToLeft)
    {
        rightToLeft = false;
        var pageBack = page != null ? page.GetComponentsInChildren<MenuButton>(true).FirstOrDefault(IsBackButton) : null;
        var asset = pageBack != null
            ? pageBack.GetComponentInChildren<LocalizationChangedEvent>(true)?.GetLocalizedAsset()
            : null;
        var text = asset != null ? asset.GetLocalizedString() : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        rightToLeft = asset!.IsRightToLeft();
        return text;
    }

    private static void OnAddressEntered(MenuPageRegions page, string text)
    {
        ForgetPopupInput();
        _draft = (text ?? "").Trim();
        if (!ServerAddress.TryParse(_draft, out var address, out var error))
        {
            Popups.ShowNow(Text.AddressInvalidHeader, Text.AddressInvalidBody(_draft, error));
            return;
        }

        if (page == null)
        {
            return;
        }

        Plugin.Runner.StartCoroutine(CheckThenContinue(page, address));
    }

    private static IEnumerator CheckThenContinue(MenuPageRegions page, ServerAddress address)
    {
        _busy = true;
        if (_addressRow != null)
        {
            _addressRow.textPing.text = Text.Checking;
            _addressRow.textPing.color = Grey;
        }

        var check = ServerCheck.RunAsync(address);
        var deadline = Time.realtimeSinceStartup + CheckTimeoutSeconds;
        while (!check.IsCompleted && Time.realtimeSinceStartup < deadline)
        {
            yield return null;
        }

        _busy = false;
        if (_addressRow != null)
        {
            _addressRow.textPing.text = "";
        }

        if (page == null)
        {
            yield break; // The player left the page meanwhile.
        }

        var status = check.IsCompleted && !check.IsFaulted ? check.Result : null;
        if (status != null && !status.Resolved)
        {
            Popups.ShowNow(Text.NotFoundHeader, Text.NotFoundBody(address.Host));
            yield break;
        }

        if (status is { GamePortClosed: true })
        {
            ShowNotRunning(address);
            yield break;
        }

        if (status is { HasStatus: true, Accepting: false })
        {
            ShowNotAccepting(status, address.Display);
            yield break;
        }

        Plugin.Log.LogInfo($"Server by address {address}: ping {status?.PingMs ?? -1} ms{(status?.PingFromAnswer == true ? " from the status answer" : "")}, status endpoint {(status?.HasStatus == true ? "'" + status.Name + "' luxon " + status.Luxon : "absent")}.");
        _typedAddress = address;
        _typedText = _draft;
        Session.ChooseServer(address, status?.Name ?? "");
        Continue(page);
    }

    /// <summary>
    /// A lobby opened on <paramref name="server"/>. If the player got there through "Server by address", the address
    /// worked: remember it for the field. Before this, a typed address was stored as soon as it parsed, so a name that
    /// never resolved stayed in the field for good.
    /// </summary>
    public static void LobbyOpened(ServerAddress server)
    {
        if (_typedAddress is { } typed && typed.SameAs(server) && _typedText.Length > 0)
        {
            Plugin.Settings.LastAddress = _typedText;
        }

        _typedAddress = null;
        _typedText = "";
    }

    /// <summary>
    /// Ctrl+V for our popups' text field (the game's field only takes typed characters), and the hint while it is
    /// empty (the game's field has no placeholder).
    /// </summary>
    private static void AfterTextInputUpdate(MenuTextInput __instance)
    {
        if (_popupInput == null || !ReferenceEquals(__instance, _popupInput))
        {
            return;
        }

        var text = TextCurrent!(__instance) ?? "";
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray());
        if ((Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) && Input.GetKeyDown(KeyCode.V))
        {
            var clipboard = GUIUtility.systemCopyBuffer ?? "";
            clean += new string(clipboard.Where(c => !char.IsControl(c) && !char.IsWhiteSpace(c)).ToArray());
        }

        if (clean.Length > __instance.maxLength)
        {
            clean = clean.Substring(0, __instance.maxLength);
        }

        if (clean != text)
        {
            TextCurrent!(__instance) = clean;
            InputTextSet!.Invoke(__instance, null);
        }

        if (clean.Length == 0 && _popupHint != null)
        {
            ShowHint(__instance, _popupHint);
        }
        else
        {
            HideHint(__instance);
        }
    }

    /// <summary>
    /// Draws the hint on screen only; <c>textCurrent</c> stays empty, so the game refuses Connect as for any empty
    /// field. The game's <c>InputTextSet</c> rewrites <c>textMain</c> every frame, so the first typed character
    /// replaces the hint. The game's field draws plain text, so rich text (for the dimming tag) is on only while the
    /// hint shows; typed text is never parsed as tags. The cursor stays at the start, as for any empty field.
    /// </summary>
    private static void ShowHint(MenuTextInput input, string hint)
    {
        if (input.textMain == null)
        {
            return;
        }

        input.textMain.richText = true;
        input.textMain.text = HintAlpha + hint;
        if (input.textCursor != null)
        {
            input.textCursor.transform.position = input.textMain.transform.position + new Vector3(1f, 0f, 0f);
        }
    }

    private static void HideHint(MenuTextInput input)
    {
        if (input != null && input.textMain != null && input.textMain.richText != _popupRichText)
        {
            input.textMain.richText = _popupRichText;
        }
    }

    private sealed class Row
    {
        public Row(string name, ServerAddress? address, RegistryCity? city)
        {
            Name = name;
            Address = address;
            City = city;
        }

        public string Name { get; }

        /// <summary>Server of a single-server row; null for a city row.</summary>
        public ServerAddress? Address { get; }

        /// <summary>City of a community row; null otherwise.</summary>
        public RegistryCity? City { get; }

        public string SavedName { get; set; } = "";

        /// <summary>The row text is final (this PC's server); do not replace it with the status name.</summary>
        public bool KeepName { get; set; }
        public MenuElementRegion Element { get; set; } = null!;
        public List<Task<ServerStatus>>? Checks { get; set; }
        public ServerStatus? Status { get; set; }

        /// <summary>City row without a usable server because every one of its servers is about to update.</summary>
        public bool Updating { get; set; }

        /// <summary>The server of the city this game would go to.</summary>
        public RegistryServer? Chosen { get; set; }

        /// <summary>City row: what the check found, for the ranking.</summary>
        public CityOutcome Outcome { get; set; } = CityOutcome.None;

        /// <summary>City row: score of the chosen server (ping plus stability penalty).</summary>
        public int Score { get; set; }

        /// <summary>
        /// City, saved or recent row: its place in the list (anchored position), handed to another row when ranked.
        /// </summary>
        public Vector2 Place { get; set; }

        /// <summary>When the ranking last moved this row or its neighbours.</summary>
        public float MovedAt { get; set; } = float.NegativeInfinity;

        public bool Shown { get; set; }
    }
}
