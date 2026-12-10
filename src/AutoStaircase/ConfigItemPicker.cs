using System.Globalization;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.ItemTypeDefinitions;
using StardewValley.Menus;

namespace AutoStaircase;

internal sealed class ConfigItemPicker : IClickableMenu
{
    private const int SlotSize = 52;
    private const int SlotStep = 56;
    private const int CategoryTabHeight = 34;
    private const int CategoryTabGap = 4;
    private const int PolicyTabsHeight = 38;
    private const int DoneSnapId = 100;
    private const int RoleTabBaseSnapId = 1_000;
    private const int SearchSnapId = 1_100;
    private const int CategoryTabBaseSnapId = 1_200;
    private const int SelectedPrevSnapId = 1_300;
    private const int SelectedNextSnapId = 1_301;
    private const int AmountSnapId = 1_310;
    private const int MoveEarlierSnapId = 1_311;
    private const int MoveLaterSnapId = 1_312;
    private const int RemoveSnapId = 1_313;
    private const int ResultPrevSnapId = 1_320;
    private const int ResultNextSnapId = 1_321;
    private const int SelectCategorySnapId = 1_330;
    private const int CancelSnapId = 1_331;
    private const int FirstResultSnapId = 10_000;
    private const int FirstSelectedSnapId = 20_000;
    private static readonly ItemHandling[] PolicyRoles = [ItemHandling.Target, ItemHandling.Priority, ItemHandling.Discard];
    private readonly record struct CategoryTab(ConfigItemCategory Category, string Label, string Name, Rectangle Bounds);
    private readonly record struct SelectedSlotView(string Id, ParsedItemData? Data, string OrderText,
        string FittedLabel, float LabelHeight);
    private readonly record struct MonsterResultView(string FittedLabel, float LabelHeight);

    private sealed class ItemPolicyDraft
    {
        private readonly Action<Dictionary<string, ItemHandling>> apply;
        internal LootCatalogScene Scene { get; }
        internal Dictionary<ItemHandling, List<string>> Items { get; }
        private readonly Dictionary<ItemHandling, HashSet<string>> itemSets;

        internal ItemPolicyDraft(LootCatalogScene scene, Dictionary<string, ItemHandling> current,
            Action<Dictionary<string, ItemHandling>> apply)
        {
            Scene = scene;
            this.apply = apply;
            Items = new Dictionary<ItemHandling, List<string>>(PolicyRoles.Length);
            itemSets = new Dictionary<ItemHandling, HashSet<string>>(PolicyRoles.Length);
            foreach (ItemHandling role in PolicyRoles)
            {
                var list = new List<string>();
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in current)
                {
                    if (MiningItemPolicy.Includes(entry.Value, role) && set.Add(entry.Key))
                        list.Add(entry.Key);
                }
                Items.Add(role, list);
                itemSets.Add(role, set);
            }
        }

        internal bool Contains(string id, ItemHandling role) => itemSets[role].Contains(id);

        internal void Add(string id, ItemHandling role)
        {
            if (role == ItemHandling.Discard)
            {
                Remove(id, ItemHandling.Target);
                Remove(id, ItemHandling.Priority);
            }
            else
                Remove(id, ItemHandling.Discard);

            if (itemSets[role].Add(id))
                Items[role].Add(id);
        }

        internal void AddBulk(string id, ItemHandling role)
        {
            if (itemSets[role].Add(id))
                Items[role].Add(id);
        }

        internal void RemoveAt(int index, ItemHandling role)
        {
            string id = Items[role][index];
            Items[role].RemoveAt(index);
            itemSets[role].Remove(id);
        }

        internal bool CanAddInBulk(string id, ItemHandling role) => !itemSets[role].Contains(id)
            && (role == ItemHandling.Discard
                ? !itemSets[ItemHandling.Target].Contains(id) && !itemSets[ItemHandling.Priority].Contains(id)
                : !itemSets[ItemHandling.Discard].Contains(id));

        internal void Apply()
        {
            var changed = Items[ItemHandling.Target].ToDictionary(id => id, _ => ItemHandling.Target, StringComparer.Ordinal);
            foreach (string id in Items[ItemHandling.Priority])
            {
                if (!changed.TryAdd(id, ItemHandling.Priority))
                    changed[id] = ItemHandling.TargetAndPriority;
            }
            foreach (string id in Items[ItemHandling.Discard])
                changed.Add(id, ItemHandling.Discard);
            apply(changed);
        }

        private void Remove(string id, ItemHandling role)
        {
            if (itemSets[role].Remove(id))
                Items[role].Remove(id);
        }
    }

    private readonly string title;
    private readonly ConfigItemKind kind;
    private List<string> selected;
    private readonly HashSet<string> selectedIds = new(StringComparer.Ordinal);
    private bool hasUnqualifiedSelected;
    private readonly Action apply;
    private readonly Func<string, string> translate;
    private readonly Action<ConfigItemPicker> close;
    private readonly ConfigItemCatalog itemCatalog;
    private readonly ConfigCatalogItem[] catalog;
    private readonly Dictionary<string, string>? monsterNames;
    private readonly MonsterIcons? monsterIcons;
    private readonly ConfigItemCategory[] categories;
    private readonly CategoryTab[] categoryTabs;
    private readonly CompareInfo nameComparison;
    private readonly TextBox search;
    private readonly Dictionary<string, int?>? prices;
    private readonly bool fixedPrices;
    private readonly TextBox? amount;
    private readonly ItemPolicyDraft? policy;
    private readonly string cancelLabel;
    private readonly string doneLabel;
    private readonly string priceActionLabel;
    private readonly string emptyAmountLabel;
    private readonly string selectCategoryLabel;
    private readonly string emptyLabel;
    private readonly string noResultsLabel;
    private readonly string invalidAmountMessage;
    private readonly (string Full, string Fitted)[] roleTabLabels;
    private ItemHandling activeRole = ItemHandling.Target;
    private ConfigCatalogItem[] matches;
    private ConfigItemCategory category;
    private string query = "";
    private Point viewport;
    private int columns;
    private int slotWidth = SlotSize;
    private int rows;
    private int resultsRow;
    private int selectedPage;
    private int focused = -1;
    private int titleOffsetY = 18;
    private int policyTabsOffsetY = 60;
    private Rectangle panel;
    private Rectangle searchBounds;
    private Rectangle selectCategory;
    private Rectangle selectedArea;
    private Rectangle selectedPrev;
    private Rectangle selectedNext;
    private Rectangle resultPrev;
    private Rectangle resultNext;
    private Rectangle moveEarlier;
    private Rectangle moveLater;
    private Rectangle remove;
    private Rectangle cancel;
    private Rectangle done;
    private Rectangle amountBounds;
    private string originalAmount = "";
    private bool invalidAmount;
    private string fittedTitle = "";
    private string fittedSelectionLabel = "";
    private string fittedFocusedName = "";
    private string fittedSelectCategoryLabel = "";
    private string fittedInvalidAmount = "";
    private SelectedSlotView[] selectedViews = [];
    private MonsterResultView[] monsterResultViews = [];

    internal ConfigItemPicker(string title, ConfigItemKind kind, string[] current, Action<string[]> apply,
        Func<string, string> translate, Action<ConfigItemPicker> close, ConfigItemCatalog itemCatalog, MonsterIcons monsterIcons)
        : this(title, kind, current, selection => apply(selection.ToArray()), translate, close, itemCatalog, null, false,
            monsterIcons: monsterIcons)
    {
    }

    internal ConfigItemPicker(string title, Dictionary<string, int?> prices, string[]? fixedItems, string? focus,
        Action<Dictionary<string, int?>> apply, Func<string, string> translate, Action<ConfigItemPicker> close,
        ConfigItemCatalog itemCatalog)
        : this(title, ConfigItemKind.Loot, fixedItems ?? prices.Keys.ToArray(), _ => apply(prices),
            translate, close, itemCatalog, prices, fixedItems is not null)
    {
        if (focus is not null)
            Focus(selected.IndexOf(focus));
        else if (selected.Count > 0)
            Focus(0);
    }

    internal ConfigItemPicker(string title, LootCatalogScene scene, Dictionary<string, ItemHandling> current,
        Action<Dictionary<string, ItemHandling>> apply, Func<string, string> translate, Action<ConfigItemPicker> close,
        ConfigItemCatalog itemCatalog)
        : this(title, new ItemPolicyDraft(scene, current, apply), translate, close, itemCatalog)
    {
    }

    private ConfigItemPicker(string title, ItemPolicyDraft policy, Func<string, string> translate,
        Action<ConfigItemPicker> close, ConfigItemCatalog itemCatalog)
        : this(title, ConfigItemKind.Loot, [], _ => policy.Apply(), translate, close, itemCatalog, null, false, policy)
    {
    }

    private ConfigItemPicker(string title, ConfigItemKind kind, string[] current, Action<List<string>> apply,
        Func<string, string> translate, Action<ConfigItemPicker> close, ConfigItemCatalog itemCatalog,
        Dictionary<string, int?>? prices, bool fixedPrices, ItemPolicyDraft? policy = null, MonsterIcons? monsterIcons = null)
    {
        this.title = title;
        this.kind = kind;
        this.policy = policy;
        this.itemCatalog = itemCatalog;
        this.monsterIcons = monsterIcons;
        selected = policy is null ? [.. current] : policy.Items[activeRole];
        this.apply = () => apply(selected);
        this.translate = translate;
        this.close = close;
        this.prices = prices;
        this.fixedPrices = fixedPrices;
        cancelLabel = translate("picker.cancel");
        doneLabel = translate("picker.apply");
        priceActionLabel = translate(fixedPrices ? "prices.reset" : "prices.delete");
        emptyAmountLabel = translate(fixedPrices ? "prices.default" : "prices.auto");
        selectCategoryLabel = translate("picker.select-category");
        emptyLabel = translate("picker.empty");
        noResultsLabel = translate("picker.no-results");
        invalidAmountMessage = string.Format(translate("prices.invalid"), ModConfig.MaximumGold);
        roleTabLabels = policy is null ? [] : new (string, string)[PolicyRoles.Length];

        CultureInfo culture = ConfigItemCatalog.CurrentCulture();
        nameComparison = culture.CompareInfo;
        if (kind == ConfigItemKind.Monster)
        {
            (monsterNames, catalog) = itemCatalog.GetMonsterCatalog(current);
        }
        else if (fixedPrices)
        {
            catalog = [];
        }
        else if (policy is not null)
        {
            catalog = itemCatalog.GetPolicyCatalog(policy.Scene, policy.Items.Values.SelectMany(items => items));
        }
        else
        {
            catalog = itemCatalog.GetKindCatalog(kind);
        }

        RebuildSelectedIndex();
        categories = [ConfigItemCategory.All, .. catalog.Select(entry => entry.Category).Where(value => value != ConfigItemCategory.All).Distinct()];
        categoryTabs = categories.Length > 1 ? new CategoryTab[categories.Length] : [];
        category = policy is { Scene: not LootCatalogScene.Volcano } && categoryTabs.Length > 0
            ? categories[1] : ConfigItemCategory.All;
        matches = catalog;
        FilterResults(refreshViews: false);
        search = new TextBox(Game1.content.Load<Texture2D>("LooseSprites\\textBox"), null, Game1.smallFont, Game1.textColor)
        {
            TitleText = translate(monsterNames is null ? "picker.search" : "picker.search-monster")
        };
        if (prices is not null)
            amount = new TextBox(Game1.content.Load<Texture2D>("LooseSprites\\textBox"), null, Game1.smallFont, Game1.textColor)
            {
                TitleText = translate("prices.amount"),
                limitWidth = false
            };
        Layout();
        if (Game1.options.SnappyMenus)
            snapToDefaultClickableComponent();
    }

    private int SelectedStart => selectedPage * columns;
    private int SelectedCount => Math.Min(columns, selected.Count - SelectedStart);
    private int LastSelectedPage => Math.Max(0, (selected.Count - 1) / columns);
    private int ResultCount => Math.Min(columns * rows, matches.Length - resultsRow * columns);
    private int LastResultRow => Math.Max(0, (matches.Length + columns - 1) / columns - rows);
    private bool IsOrdered => prices is null && (policy is null || activeRole == ItemHandling.Discard);
    private bool CanSelectCategory => prices is null && category != ConfigItemCategory.All;

    public override bool readyToClose() => false;

    public override void update(GameTime time)
    {
        string text = search.Text.Trim();
        if (text != query)
        {
            if (query.Length == 0 && text.Length > 0)
                category = ConfigItemCategory.All;
            query = text;
            FilterResults();
        }

        if (viewport.X != Game1.uiViewport.Width || viewport.Y != Game1.uiViewport.Height)
            Layout();
    }

    public override void receiveLeftClick(int x, int y, bool playSound = true)
    {
        var point = new Point(x, y);
        if (TryHandleImmediateClick(point))
            return;
        if (!SaveAmount())
            return;

        ReleaseKeyboard();
        if (TryHandleNavigationClick(point) || TryHandleActionButtonClick(point))
            return;

        TryHandleSlotClick(point);
    }

    private bool TryHandleImmediateClick(Point point)
    {
        if (cancel.Contains(point))
        {
            Close();
            return true;
        }
        if (prices is not null && focused >= 0 && remove.Contains(point))
        {
            ReleaseKeyboard();
            RemoveFocused();
            return true;
        }
        if (amount is not null && focused >= 0 && amountBounds.Contains(point))
        {
            ReleaseKeyboard();
            amount.Update();
            return true;
        }
        if (LastSelectedPage > 0 && (selectedPrev.Contains(point) || selectedNext.Contains(point)))
        {
            ScrollSelected(selectedPrev.Contains(point) ? -1 : 1);
            return true;
        }
        return false;
    }

    private bool TryHandleNavigationClick(Point point)
    {
        if (policy is not null)
        {
            for (int i = 0; i < PolicyRoles.Length; i++)
            {
                if (!RoleTab(i).Contains(point) || activeRole == PolicyRoles[i])
                    continue;
                SwitchRole(PolicyRoles[i]);
                return true;
            }
        }
        if (!fixedPrices && searchBounds.Contains(point))
        {
            search.Update();
            return true;
        }
        foreach (CategoryTab tab in categoryTabs)
        {
            if (!CategoryBounds(tab).Contains(point))
                continue;
            category = tab.Category;
            FilterResults();
            return true;
        }
        if (CanSelectCategory && selectCategory.Contains(point))
        {
            ChooseCategory();
            return true;
        }
        return false;
    }

    private bool TryHandleActionButtonClick(Point point)
    {
        if (done.Contains(point))
        {
            apply();
            Close();
            return true;
        }
        if (resultPrev.Contains(point))
        {
            ScrollResults(-rows);
            return true;
        }
        if (resultNext.Contains(point))
        {
            ScrollResults(rows);
            return true;
        }
        if (focused >= 0 && remove.Contains(point))
        {
            RemoveFocused();
            return true;
        }
        if (focused >= 0 && IsOrdered && moveEarlier.Contains(point))
        {
            Move(-1);
            return true;
        }
        if (focused >= 0 && IsOrdered && moveLater.Contains(point))
        {
            Move(1);
            return true;
        }
        return false;
    }

    private void TryHandleSlotClick(Point point)
    {
        for (int i = 0; i < SelectedCount; i++)
        {
            if (!SelectedSlot(i).Contains(point))
                continue;
            Focus(SelectedStart + i);
            return;
        }
        for (int i = 0; i < ResultCount; i++)
        {
            if (!ResultSlot(i).Contains(point))
                continue;
            ConfigCatalogItem entry = matches[resultsRow * columns + i];
            if (CanChoose(entry))
                Choose(entry.Id);
            return;
        }
    }

    public override void receiveKeyPress(Keys key)
    {
        if (key == Keys.Escape)
            Cancel();
        else if ((search.Selected || amount?.Selected == true) && key == Keys.Enter && SaveAmount())
            ReleaseKeyboard();
    }

    public override void receiveGamePadButton(Buttons button)
    {
        switch (button)
        {
            case Buttons.B:
                Cancel();
                break;
            case Buttons.LeftTrigger when !fixedPrices:
                ScrollResults(-rows, playSound: true);
                break;
            case Buttons.RightTrigger when !fixedPrices:
                ScrollResults(rows, playSound: true);
                break;
            case Buttons.LeftShoulder:
                if (LastSelectedPage > 0)
                    ScrollSelected(-1, playSound: true);
                else if (policy is not null)
                    StepRole(-1);
                break;
            case Buttons.RightShoulder:
                if (LastSelectedPage > 0)
                    ScrollSelected(1, playSound: true);
                else if (policy is not null)
                    StepRole(1);
                break;
        }
    }

    public override bool overrideSnappyMenuCursorMovementBan() => true;

    public override void populateClickableComponentList()
    {
        allClickableComponents = [];

        if (policy is not null)
        {
            for (int i = 0; i < PolicyRoles.Length; i++)
                AddSnapComponent(RoleTab(i), $"role-{i}", RoleTabBaseSnapId + i);
        }

        if (!fixedPrices)
            AddSnapComponent(searchBounds, "search", SearchSnapId);

        for (int i = 0; i < categoryTabs.Length; i++)
            AddSnapComponent(CategoryBounds(categoryTabs[i]), $"category-{i}", CategoryTabBaseSnapId + i);

        for (int i = 0; i < SelectedCount; i++)
            AddSnapComponent(SelectedSlot(i), $"selected-{i}", FirstSelectedSnapId + i);

        if (LastSelectedPage > 0)
        {
            AddSnapComponent(selectedPrev, "selected-prev", SelectedPrevSnapId);
            AddSnapComponent(selectedNext, "selected-next", SelectedNextSnapId);
        }

        if (focused >= 0)
        {
            if (amount is not null)
                AddSnapComponent(amountBounds, "amount", AmountSnapId);
            if (IsOrdered)
            {
                AddSnapComponent(moveEarlier, "move-earlier", MoveEarlierSnapId);
                AddSnapComponent(moveLater, "move-later", MoveLaterSnapId);
            }
            AddSnapComponent(remove, "remove", RemoveSnapId);
        }

        for (int i = 0; i < ResultCount; i++)
            AddSnapComponent(ResultSlot(i), $"result-{i}", FirstResultSnapId + i);

        if (LastResultRow > 0)
        {
            AddSnapComponent(resultPrev, "result-prev", ResultPrevSnapId);
            AddSnapComponent(resultNext, "result-next", ResultNextSnapId);
        }

        if (CanSelectCategory)
            AddSnapComponent(selectCategory, "select-category", SelectCategorySnapId);

        AddSnapComponent(cancel, "cancel", CancelSnapId);
        AddSnapComponent(done, "done", DoneSnapId);
    }

    public override void snapToDefaultClickableComponent()
    {
        if (allClickableComponents is not { Count: > 0 })
            return;

        currentlySnappedComponent = getComponentWithID(FirstResultSnapId)
            ?? getComponentWithID(FirstSelectedSnapId)
            ?? getComponentWithID(DoneSnapId)
            ?? allClickableComponents[0];
        snapCursorToCurrentSnappedComponent();
    }

    public override void receiveScrollWheelAction(int direction)
    {
        if (selectedArea.Contains(Game1.getMousePosition()))
            ScrollSelected(-Math.Sign(direction));
        else if (!fixedPrices)
            ScrollResults(-Math.Sign(direction));
    }

    internal void Cancel()
    {
        if (search.Selected || amount?.Selected == true)
            ReleaseKeyboard();
        else
            Close();
    }

    internal void ReleaseKeyboard()
    {
        if (search.Selected)
            search.Selected = false;
        if (amount?.Selected == true)
            amount.Selected = false;
    }

    public override void draw(SpriteBatch batch)
    {
        Point mouse = Game1.getMousePosition();
        string? hover = null;
        batch.Draw(Game1.staminaRect, new Rectangle(0, 0, viewport.X, viewport.Y), new Color(0, 0, 0, 180));
        drawTextureBox(batch, panel.X, panel.Y, panel.Width, panel.Height, Color.White);

        DrawHeader(batch, mouse, ref hover);
        DrawSelectedSection(batch, mouse, ref hover);
        DrawFocusedControls(batch, mouse, ref hover);
        DrawResultsSection(batch, mouse, ref hover);
        DrawFooter(batch, mouse, ref hover);

        if (hover is not null)
            drawHoverText(batch, hover, Game1.smallFont);
        drawMouse(batch);
    }

    private void DrawHeader(SpriteBatch batch, Point mouse, ref string? hover)
    {
        Text(batch, fittedTitle, new Vector2(panel.X + 32, panel.Y + titleOffsetY), Game1.dialogueFont);
        if (policy is not null)
        {
            for (int i = 0; i < PolicyRoles.Length; i++)
            {
                ItemHandling role = PolicyRoles[i];
                Rectangle tab = RoleTab(i);
                var (fullLabel, fittedLabel) = roleTabLabels[i];
                DrawButton(batch, tab, fittedLabel, selected: activeRole == role);
                if (fittedLabel != fullLabel && tab.Contains(mouse))
                    hover = fullLabel;
            }
        }
        if (!fixedPrices)
        {
            search.Draw(batch);
            if (search.Text.Length == 0 && !search.Selected)
                Text(batch, search.TitleText, new Vector2(search.X + 12, search.Y + 7), color: Color.SaddleBrown);
        }
        foreach (CategoryTab tab in categoryTabs)
        {
            Rectangle bounds = CategoryBounds(tab);
            DrawButton(batch, bounds, tab.Label, selected: tab.Category == category);
            if (tab.Label != tab.Name && bounds.Contains(mouse))
                hover = tab.Name;
        }
    }

    private void DrawSelectedSection(SpriteBatch batch, Point mouse, ref string? hover)
    {
        Text(batch, fittedSelectionLabel, selectedArea.Location.ToVector2());
        for (int i = 0; i < selectedViews.Length; i++)
        {
            SelectedSlotView view = selectedViews[i];
            int index = SelectedStart + i;
            Rectangle slot = SelectedSlot(i);
            DrawChoice(batch, slot, view.Id, view.Data, index == focused || slot.Contains(mouse),
                fittedMonsterLabel: view.FittedLabel, monsterLabelHeight: view.LabelHeight);
            if (IsOrdered && monsterNames is null)
                Text(batch, view.OrderText, new Vector2(slot.X + 2, slot.Y + 1), scale: 0.7f);
            if (slot.Contains(mouse))
                hover = Describe(view.Data, view.Id);
        }

        DrawPager(batch, selectedPrev, selectedNext, selectedPage > 0, selectedPage < LastSelectedPage);
    }

    private void DrawFocusedControls(SpriteBatch batch, Point mouse, ref string? hover)
    {
        if (focused < 0)
        {
            if (selected.Count == 0)
                Text(batch, emptyLabel, new Vector2(panel.X + 36, selectedPrev.Y + 12));
            return;
        }

        Text(batch, fittedFocusedName, new Vector2(panel.X + 32, remove.Y + 7));
        if (amount is not null)
        {
            amount.Draw(batch);
            if (amount.Text.Length == 0 && !amount.Selected)
                Text(batch, emptyAmountLabel, new Vector2(amount.X + 10, amount.Y + 7), color: Color.SaddleBrown);
            if (amount.Text.Length > 0)
                Text(batch, "g", new Vector2(amountBounds.Right + 5, amount.Y + 7));
            DrawButton(batch, remove, priceActionLabel);
            if (!fixedPrices && amountBounds.Contains(mouse))
                hover = translate("prices.amount-help");
            return;
        }

        if (IsOrdered)
        {
            DrawButton(batch, moveEarlier, "<", focused > 0);
            DrawButton(batch, moveLater, ">", focused + 1 < selected.Count);
            if (moveEarlier.Contains(mouse))
                hover = translate("picker.move-left");
            else if (moveLater.Contains(mouse))
                hover = translate("picker.move-right");
        }
        DrawButton(batch, remove, "X");
        if (remove.Contains(mouse))
            hover = translate("picker.remove");
    }

    private void DrawResultsSection(SpriteBatch batch, Point mouse, ref string? hover)
    {
        int count = ResultCount;
        int startIndex = resultsRow * columns;
        for (int i = 0; i < count; i++)
        {
            ConfigCatalogItem entry = matches[startIndex + i];
            Rectangle slot = ResultSlot(i);
            bool checkedItem = IsSelected(entry.Id);
            bool eligible = CanChoose(entry);
            string fittedMonster = monsterNames is not null && i < monsterResultViews.Length ? monsterResultViews[i].FittedLabel : "";
            float monsterHeight = monsterNames is not null && i < monsterResultViews.Length ? monsterResultViews[i].LabelHeight : 0;
            DrawChoice(batch, slot, entry.Id, entry.Data, checkedItem || slot.Contains(mouse), eligible,
                fittedMonsterLabel: fittedMonster, monsterLabelHeight: monsterHeight);
            if (slot.Contains(mouse))
                hover = Describe(entry.Data, entry.Id) + (eligible ? "" : $"\n{translate(activeRole == ItemHandling.Target ? "policy.cannot-target" : "policy.cannot-discard")}");
        }
        if (!fixedPrices && matches.Length == 0)
            Text(batch, noResultsLabel, new Vector2(panel.X + 36, resultPrev.Y + 9));

        DrawPager(batch, resultPrev, resultNext, resultsRow > 0, resultsRow < LastResultRow);
    }

    private void DrawFooter(SpriteBatch batch, Point mouse, ref string? hover)
    {
        DrawButton(batch, cancel, cancelLabel);
        DrawButton(batch, done, doneLabel);
        if (CanSelectCategory && selectCategory.Width > 0)
        {
            DrawButton(batch, selectCategory, fittedSelectCategoryLabel);
            if (selectCategory.Contains(mouse))
                hover = translate("picker.select-category-help");
        }
        if (invalidAmount)
            Text(batch, fittedInvalidAmount, new Vector2(panel.X + 32, done.Y + 9), color: Color.DarkRed);
    }

    private ParsedItemData? ResolveSelection(string id) =>
        monsterNames is null && (prices is null || ItemRegistry.IsQualifiedItemId(id)) ? itemCatalog.Resolve(kind, id) : null;

    internal static ParsedItemData? Resolve(ConfigItemKind kind, string? id) => ConfigItemCatalog.ResolveUncached(kind, id);

    internal static bool CanTrackHarvest(string id) => ConfigItemCatalog.CanTrackHarvest(id);

    internal static int MeasureButtonWidth(string label, int minWidth, int padding = 28) =>
        Math.Max(minWidth, (int)Math.Ceiling(Game1.smallFont.MeasureString(label).X) + padding);

    internal static void DrawButton(SpriteBatch batch, Rectangle bounds, string label, bool enabled = true, bool selected = false)
    {
        Color tint = !enabled ? Color.Gray : selected ? Color.Gold : bounds.Contains(Game1.getMousePosition()) ? Color.Wheat : Color.White;
        Box(batch, bounds, tint);
        Vector2 position = bounds.Center.ToVector2() - Game1.smallFont.MeasureString(label) / 2;
        Text(batch, label, position);
    }

    internal static void DrawIcon(SpriteBatch batch, ParsedItemData? data, Rectangle bounds)
    {
        if (data is null)
        {
            Text(batch, "?", bounds.Center.ToVector2() - Game1.smallFont.MeasureString("?") / 2);
            return;
        }

        DrawIcon(batch, data.GetTexture(), data.GetSourceRect(), bounds, Color.White);
    }

    internal static void DrawIcon(SpriteBatch batch, MonsterIcons.Icon icon, Rectangle bounds) =>
        DrawIcon(batch, icon.Texture, icon.Source, bounds, icon.Tint);

    private static void DrawIcon(SpriteBatch batch, Texture2D texture, Rectangle source, Rectangle bounds, Color tint)
    {
        float scale = Math.Min((float)bounds.Width / source.Width, (float)bounds.Height / source.Height);
        var position = bounds.Center.ToVector2() - new Vector2(source.Width, source.Height) * (scale / 2);
        batch.Draw(texture, position, source, tint, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
    }

    private void Layout()
    {
        int selectedAnchor = focused >= 0 ? focused : SelectedStart;
        viewport = new Point(Game1.uiViewport.Width, Game1.uiViewport.Height);
        int maxWidth = Math.Max(240, viewport.X - 16);
        int maxHeight = Math.Max(200, viewport.Y - 16);
        int width = Math.Min(896, maxWidth);
        int policySpace = policy is null ? 0 : PolicyTabsHeight;
        int priceSpacing = prices is not null ? 8 : 0;
        int categorySpace = LayoutCategoryTabs(width - 64);
        int menuSpace = 302 + priceSpacing + policySpace + categorySpace;

        bool compact = !fixedPrices && SlotStep + menuSpace > maxHeight;
        titleOffsetY = compact ? 10 : 18;
        policyTabsOffsetY = compact ? 48 : 60;
        int selectedOffsetY = fixedPrices ? 100 : (compact ? 84 + (policy is null ? 0 : 34) : 96 + policySpace);
        int searchHeight = compact ? 34 : 40;
        int buttonHeight = compact ? 34 : 40;
        int bottomMargin = compact ? 10 : 20;
        int footerGap = compact ? 6 : 14;
        int searchOffsetY = compact
            ? selectedOffsetY + SlotSize + 2 + (prices is not null ? 40 : 32) + 4
            : 184 + priceSpacing + policySpace;

        int effectiveMenuSpace = compact
            ? searchOffsetY + searchHeight + CategoryTabGap + categorySpace + footerGap + buttonHeight + bottomMargin
            : menuSpace;
        rows = fixedPrices ? 0 : Math.Clamp((maxHeight - effectiveMenuSpace) / SlotStep, 1, 6);
        int height = fixedPrices
            ? Math.Min(279, maxHeight)
            : Math.Min(rows * SlotStep + effectiveMenuSpace, maxHeight);
        panel = new Rectangle((viewport.X - width) / 2, Math.Max(8, (viewport.Y - height) / 2), width, height);

        slotWidth = monsterNames is null ? SlotSize : Math.Clamp(width - 124, SlotSize, 240);
        columns = Math.Max(1, (width - 124) / SlotStride);
        selectedPage = Math.Min(selectedAnchor / columns, LastSelectedPage);
        int controlsX = panel.Right - 76;
        searchBounds = new Rectangle(panel.X + 32, panel.Y + searchOffsetY, panel.Width - 64, searchHeight);
        search.X = searchBounds.X;
        search.Y = searchBounds.Y;
        search.Width = searchBounds.Width;
        search.Height = searchBounds.Height;
        selectedPrev = new Rectangle(controlsX, panel.Y + selectedOffsetY, 44, SlotSize / 2);
        selectedNext = selectedPrev with { Y = selectedPrev.Bottom };
        selectedArea = new Rectangle(panel.X + 32, selectedPrev.Y - 30, panel.Width - 64, SlotSize + 30);
        resultPrev = new Rectangle(controlsX, searchBounds.Bottom + CategoryTabGap + categorySpace, 44, 28);
        resultNext = resultPrev with { Y = resultPrev.Y + 28 };
        remove = new Rectangle(controlsX, selectedNext.Bottom + 2, 44, 32);
        if (amount is not null)
        {
            int actionWidth = MeasureButtonWidth(priceActionLabel, 96, padding: 24);
            remove = new Rectangle(panel.Right - 32 - actionWidth, remove.Y, actionWidth, 40);
            int amountWidth = Math.Max(120, (int)Math.Ceiling(Game1.smallFont.MeasureString(ModConfig.MaximumGold.ToString(CultureInfo.InvariantCulture)).X) + 24);
            amountBounds = new Rectangle(remove.X - 32 - amountWidth, remove.Y, amountWidth, 40);
            amount.X = amountBounds.X;
            amount.Y = amountBounds.Y;
            amount.Width = amountBounds.Width;
            amount.Height = amountBounds.Height;
        }
        moveEarlier = remove with { X = remove.X - 94 };
        moveLater = remove with { X = remove.X - 47 };

        int doneWidth = MeasureButtonWidth(doneLabel, 108);
        int cancelWidth = MeasureButtonWidth(cancelLabel, 108);
        int buttonY = panel.Bottom - bottomMargin - buttonHeight;
        done = new Rectangle(panel.Right - 32 - doneWidth, buttonY, doneWidth, buttonHeight);
        cancel = new Rectangle(done.X - 12 - cancelWidth, buttonY, cancelWidth, buttonHeight);
        int maxSelectCategoryWidth = Math.Max(0, cancel.X - panel.X - 44);
        int selectCategoryWidth = Math.Min(MeasureButtonWidth(selectCategoryLabel, 160), maxSelectCategoryWidth);
        selectCategory = new Rectangle(panel.X + 32, buttonY, selectCategoryWidth, buttonHeight);

        if (!fixedPrices)
        {
            int visibleResultSpace = Math.Max(SlotSize, buttonY - footerGap - resultPrev.Y);
            rows = Math.Clamp(visibleResultSpace / SlotStep, 1, rows);
        }

        fittedTitle = Fit(title, panel.Width - 64, Game1.dialogueFont);
        fittedSelectCategoryLabel = Fit(selectCategoryLabel, Math.Max(0, selectCategory.Width - 16));
        fittedInvalidAmount = Fit(invalidAmountMessage, Math.Max(0, cancel.X - panel.X - 42));
        RefreshRoleTabLabels();
        ScrollResults(0);
        RefreshSelectedView();
        RefreshFocusedView();
        RefreshClickableComponents();
    }

    private int LayoutCategoryTabs(int availableWidth)
    {
        if (categoryTabs.Length == 0)
            return 0;

        int rowStep = CategoryTabHeight + CategoryTabGap;
        int height = FitTabs(availableWidth);
        if (height <= 2 * rowStep)
            return height;

        int columnsPerRow = (categoryTabs.Length + 1) / 2;
        return FitTabs(Math.Max(40, (availableWidth + CategoryTabGap) / columnsPerRow - CategoryTabGap));

        int FitTabs(int maximumTabWidth)
        {
            int x = 0;
            int y = 0;
            for (int i = 0; i < categoryTabs.Length; i++)
            {
                string label = CategoryName(categories[i]);
                int width = Math.Min(maximumTabWidth, (int)Math.Ceiling(Game1.smallFont.MeasureString(label).X) + 24);
                if (x > 0 && x + width > availableWidth)
                {
                    x = 0;
                    y += rowStep;
                }
                categoryTabs[i] = new CategoryTab(categories[i], Fit(label, width - 16), label,
                    new Rectangle(x, y, width, CategoryTabHeight));
                x += width + CategoryTabGap;
            }
            return y + rowStep;
        }
    }

    private Rectangle CategoryBounds(CategoryTab tab)
    {
        Rectangle bounds = tab.Bounds;
        bounds.Offset(searchBounds.X, searchBounds.Bottom + CategoryTabGap);
        return bounds;
    }

    private int SlotStride => slotWidth + (SlotStep - SlotSize);

    private Rectangle SelectedSlot(int index) => new(panel.X + 32 + index * SlotStride, selectedPrev.Y, slotWidth, SlotSize);

    private Rectangle RoleTab(int index)
    {
        int width = (panel.Width - 64) / PolicyRoles.Length;
        return new Rectangle(panel.X + 32 + index * width, panel.Y + policyTabsOffsetY, width - 4, 34);
    }

    private Rectangle ResultSlot(int index) => new(panel.X + 32 + index % columns * SlotStride,
        resultPrev.Y + index / columns * SlotStep, slotWidth, SlotSize);

    private void SwitchRole(ItemHandling role)
    {
        activeRole = role;
        selected = policy!.Items[activeRole];
        selectedPage = 0;
        Focus(-1);
        RefreshSelectedView();
        RefreshClickableComponents();
        Game1.playSound("shwip");
    }

    private void StepRole(int by)
    {
        int currentIndex = Array.IndexOf(PolicyRoles, activeRole);
        int nextIndex = Math.Clamp(currentIndex + by, 0, PolicyRoles.Length - 1);
        if (nextIndex != currentIndex && SaveAmount())
        {
            ReleaseKeyboard();
            SwitchRole(PolicyRoles[nextIndex]);
        }
    }

    private void ScrollSelected(int by, bool playSound = false)
    {
        int page = Math.Clamp(selectedPage + by, 0, LastSelectedPage);
        if (page == selectedPage || !SaveAmount())
            return;

        ReleaseKeyboard();
        selectedPage = page;
        Focus(-1);
        RefreshSelectedView();
        RefreshClickableComponents();
        if (playSound)
            Game1.playSound("shwip");
    }

    private void ScrollResults(int by, bool playSound = false)
    {
        int nextRow = Math.Clamp(resultsRow + by, 0, LastResultRow);
        bool changed = nextRow != resultsRow;
        resultsRow = nextRow;
        RefreshResultViews();
        if (changed)
        {
            RefreshClickableComponents();
            if (playSound)
                Game1.playSound("shwip");
        }
    }

    private string CategoryName(ConfigItemCategory value) => translate($"picker.category.{value.ToString().ToLowerInvariant()}");

    private void FilterResults(bool refreshViews = true)
    {
        matches = query.Length == 0 && category == ConfigItemCategory.All ? catalog : catalog.Where(entry =>
            (category == ConfigItemCategory.All || entry.Category == category) && (query.Length == 0
                || nameComparison.IndexOf(entry.Name, query, CompareOptions.IgnoreCase) >= 0
                || entry.Data?.InternalName.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || entry.Id.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        resultsRow = 0;
        if (refreshViews)
        {
            RefreshResultViews();
            RefreshClickableComponents();
        }
    }

    private void RebuildSelectedIndex()
    {
        selectedIds.Clear();
        hasUnqualifiedSelected = false;
        if (policy is not null)
            return;

        foreach (string existing in selected)
            AddSelectedToIndex(existing);
    }

    private void AddSelectedToIndex(string id)
    {
        if (policy is not null)
            return;

        string trimmed = id.Trim();
        selectedIds.Add(trimmed);
        if (prices is null && kind != ConfigItemKind.Monster && !trimmed.StartsWith('('))
        {
            if (kind == ConfigItemKind.Loot)
                hasUnqualifiedSelected = true;
            else
                selectedIds.Add(ConfigItemCatalog.TypePrefix(kind) + trimmed);
        }
    }

    private bool IsSelected(string id)
    {
        if (policy is not null)
            return policy.Contains(id, activeRole);
        if (selectedIds.Contains(id))
            return true;
        if (!hasUnqualifiedSelected || prices is not null || kind == ConfigItemKind.Monster)
            return false;

        int prefixEnd = id.IndexOf(')');
        return prefixEnd >= 0 && selectedIds.Contains(id[(prefixEnd + 1)..]);
    }

    private int FindSelected(string id) => prices is null && policy is null
        ? selected.FindIndex(existing => ModConfig.ItemMatches(existing, id)) : selected.IndexOf(id);

    private bool CanChoose(ConfigCatalogItem entry) => policy is null || activeRole switch
    {
        ItemHandling.Target => entry.CanTarget,
        ItemHandling.Discard => entry.CanDiscard,
        _ => true
    };

    private void ChooseCategory()
    {
        int firstAdded = selected.Count;
        foreach (ConfigCatalogItem entry in catalog)
        {
            string id = entry.Id;
            if (entry.Category != category || !CanChoose(entry))
                continue;

            if (policy is not null)
            {
                if (policy.CanAddInBulk(id, activeRole))
                    policy.AddBulk(id, activeRole);
            }
            else if (!IsSelected(id))
            {
                selected.Add(id);
                AddSelectedToIndex(id);
            }
        }
        if (selected.Count > firstAdded)
        {
            Focus(firstAdded);
            RefreshRoleTabLabels();
            RefreshSelectedView();
            RefreshClickableComponents();
            Game1.playSound("coin");
        }
    }

    private void Choose(string id)
    {
        int index = IsSelected(id) ? FindSelected(id) : -1;
        if (index < 0)
        {
            index = selected.Count;
            if (policy is not null)
                policy.Add(id, activeRole);
            else
            {
                selected.Add(id);
                AddSelectedToIndex(id);
            }
            prices?.Add(id, null);
            RefreshRoleTabLabels();
            Game1.playSound("coin");
        }
        Focus(index);
        RefreshSelectedView();
        RefreshClickableComponents();
        if (amount is not null)
            amount.Selected = true;
    }

    private void Move(int by)
    {
        int next = focused + by;
        if (next < 0 || next >= selected.Count)
            return;

        (selected[focused], selected[next]) = (selected[next], selected[focused]);
        Focus(next);
        RefreshSelectedView();
        RefreshClickableComponents();
        Game1.playSound("shwip");
    }

    private void RemoveFocused()
    {
        prices?.Remove(selected[focused]);
        if (policy is not null)
        {
            policy.RemoveAt(focused, activeRole);
            RefreshRoleTabLabels();
        }
        else if (!fixedPrices)
        {
            selected.RemoveAt(focused);
            RebuildSelectedIndex();
        }
        Focus(Math.Min(focused, selected.Count - 1));
        RefreshSelectedView();
        RefreshClickableComponents();
        Game1.playSound("bigDeSelect");
    }

    private void Focus(int index)
    {
        focused = index;
        int nextPage = index >= 0 ? index / columns : Math.Min(selectedPage, LastSelectedPage);
        bool pageChanged = nextPage != selectedPage;
        selectedPage = nextPage;
        if (amount is not null)
        {
            originalAmount = index >= 0 && prices!.GetValueOrDefault(selected[index]) is int value
                ? value.ToString(CultureInfo.InvariantCulture) : "";
            amount.Text = originalAmount;
            invalidAmount = false;
        }
        if (pageChanged)
            RefreshSelectedView();
        RefreshFocusedView();
        RefreshClickableComponents();
    }

    private void RefreshRoleTabLabels()
    {
        if (policy is null)
            return;

        for (int i = 0; i < PolicyRoles.Length; i++)
        {
            ItemHandling role = PolicyRoles[i];
            string full = $"{RoleName(role)} ({policy.Items[role].Count})";
            int maxWidth = Math.Max(0, RoleTab(i).Width - 16);
            roleTabLabels[i] = (full, Fit(full, maxWidth));
        }
    }

    private void RefreshSelectedView()
    {
        string selectionLabel = selected.Count == 0
            ? translate("picker.selected")
            : string.Format(translate("picker.selected-range"), SelectedStart + 1, SelectedStart + SelectedCount, selected.Count);
        fittedSelectionLabel = Fit(selectionLabel, selectedArea.Width);

        int count = SelectedCount;
        if (selectedViews.Length != count)
            selectedViews = count == 0 ? [] : new SelectedSlotView[count];

        for (int i = 0; i < count; i++)
        {
            int index = SelectedStart + i;
            string id = selected[index];
            ParsedItemData? data = ResolveSelection(id);
            string orderText = (index + 1).ToString(CultureInfo.InvariantCulture);
            string fittedLabel = "";
            float labelHeight = 0;
            if (monsterNames is not null)
                (fittedLabel, labelHeight) = MeasureMonsterLabel(id, $"{orderText}. {monsterNames[id]}");

            selectedViews[i] = new SelectedSlotView(id, data, orderText, fittedLabel, labelHeight);
        }
    }

    private void RefreshFocusedView()
    {
        if (focused < 0 || focused >= selected.Count)
        {
            fittedFocusedName = "";
            return;
        }

        string id = selected[focused];
        int availableWidth = (amount is not null ? amountBounds.X : IsOrdered ? moveEarlier.X : remove.X) - panel.X - 46;
        string name = monsterNames?[id] ?? ResolveSelection(id)?.DisplayName ?? (prices is null ? id : translate("prices.unknown"));
        fittedFocusedName = Fit(name, availableWidth);
    }

    private void RefreshResultViews()
    {
        if (monsterNames is null)
        {
            monsterResultViews = [];
            return;
        }

        int count = ResultCount;
        if (monsterResultViews.Length != count)
            monsterResultViews = count == 0 ? [] : new MonsterResultView[count];

        int startIndex = resultsRow * columns;
        for (int i = 0; i < count; i++)
        {
            string id = matches[startIndex + i].Id;
            var (fittedLabel, labelHeight) = MeasureMonsterLabel(id, monsterNames[id]);
            monsterResultViews[i] = new MonsterResultView(fittedLabel, labelHeight);
        }
    }

    private (string FittedLabel, float LabelHeight) MeasureMonsterLabel(string id, string label)
    {
        bool withIcon = slotWidth >= 96 && monsterIcons!.Get(id) is not null;
        int maxTextWidth = withIcon ? slotWidth - 60 : slotWidth - 16;
        string fitted = Fit(label, maxTextWidth);
        return (fitted, Game1.smallFont.MeasureString(fitted).Y);
    }

    private void RefreshClickableComponents()
    {
        int? previousId = currentlySnappedComponent?.myID;
        populateClickableComponentList();
        if (!Game1.options.SnappyMenus)
            return;

        if (previousId is int id && getComponentWithID(id) is { } match)
        {
            currentlySnappedComponent = match;
            snapCursorToCurrentSnappedComponent();
        }
        else
        {
            snapToDefaultClickableComponent();
        }
    }

    private void AddSnapComponent(Rectangle bounds, string name, int id)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        allClickableComponents.Add(new ClickableComponent(bounds, name)
        {
            myID = id,
            upNeighborID = ClickableComponent.SNAP_AUTOMATIC,
            downNeighborID = ClickableComponent.SNAP_AUTOMATIC,
            leftNeighborID = ClickableComponent.SNAP_AUTOMATIC,
            rightNeighborID = ClickableComponent.SNAP_AUTOMATIC
        });
    }

    private bool SaveAmount()
    {
        if (amount is null || focused < 0 || amount.Text == originalAmount)
        {
            invalidAmount = false;
            return true;
        }

        string text = amount.Text.Trim();
        string id = selected[focused];
        if (text.Length == 0)
        {
            if (fixedPrices)
                prices!.Remove(id);
            else
                prices![id] = null;
        }
        else if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            && value <= ModConfig.MaximumGold)
            prices![id] = value;
        else
        {
            invalidAmount = true;
            return false;
        }
        amount.Text = text;
        originalAmount = text;
        invalidAmount = false;
        return true;
    }

    private void Close()
    {
        ReleaseKeyboard();
        Game1.playSound("bigDeSelect");
        close(this);
    }

    private string Describe(ParsedItemData? data, string id)
    {
        if (monsterNames is not null)
            return monsterNames[id] == id ? id : $"{monsterNames[id]}\n{id}";

        if (policy is not null)
        {
            string roleLabels = string.Join(" · ", PolicyRoles.Where(role => policy.Contains(id, role)).Select(RoleName));
            string label = data is null ? id : $"{data.DisplayName}\n{data.QualifiedItemId}";
            return $"{label}\n{(roleLabels.Length == 0 ? translate("policy.normal") : roleLabels)}";
        }
        if (prices is null)
            return data is null ? id : $"{data.DisplayName}\n{data.QualifiedItemId}";

        string name = data?.DisplayName ?? $"{translate("prices.unknown")}\n{id}";
        if (!prices.TryGetValue(id, out int? amount) && !fixedPrices)
            return $"{name}\n{translate("prices.add")}";

        string value = amount is int gold ? $"{gold} g" : emptyAmountLabel;
        return $"{name}\n{value}";
    }

    private string RoleName(ItemHandling role) => translate($"policy.{role.ToString().ToLowerInvariant()}");

    internal static string Fit(string text, int width, SpriteFont? font = null)
    {
        font ??= Game1.smallFont;
        if (text.Length == 0 || width <= 0)
            return width <= 0 ? "" : text;
        if (font.MeasureString(text).X <= width)
            return text;

        const string ellipsis = "...";
        if (font.MeasureString(ellipsis).X > width)
            return ellipsis;

        int low = 0;
        int high = text.Length - 1;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (font.MeasureString(text[..mid] + ellipsis).X <= width)
                low = mid;
            else
                high = mid - 1;
        }
        return text[..low] + ellipsis;
    }

    private static void DrawPager(SpriteBatch batch, Rectangle previous, Rectangle next, bool canGoBack, bool canGoOn)
    {
        if (!canGoBack && !canGoOn)
            return;
        DrawButton(batch, previous, "<", canGoBack);
        DrawButton(batch, next, ">", canGoOn);
    }

    private static void DrawSlot(SpriteBatch batch, Rectangle cell, ParsedItemData? data, bool highlighted, bool eligible = true)
    {
        Box(batch, cell, !eligible ? Color.Gray : highlighted ? Color.Gold : Color.Wheat);
        cell.Inflate(-6, -6);
        DrawIcon(batch, data, cell);
    }

    private void DrawChoice(SpriteBatch batch, Rectangle cell, string id, ParsedItemData? data, bool highlighted,
        bool eligible = true, string fittedMonsterLabel = "", float monsterLabelHeight = 0)
    {
        if (monsterNames is null)
        {
            DrawSlot(batch, cell, data, highlighted, eligible);
            return;
        }

        if (cell.Width < 96 || monsterIcons!.Get(id) is not { } icon)
        {
            DrawButton(batch, cell, fittedMonsterLabel, selected: highlighted);
            return;
        }

        Box(batch, cell, highlighted ? Color.Gold : Color.White);
        var iconBounds = new Rectangle(cell.X + 6, cell.Y + 6, 40, 40);
        DrawIcon(batch, icon, iconBounds);
        Text(batch, fittedMonsterLabel, new Vector2(iconBounds.Right + 6, cell.Center.Y - monsterLabelHeight / 2));
    }

    private static void Box(SpriteBatch batch, Rectangle bounds, Color tint) =>
        drawTextureBox(batch, Game1.menuTexture, new Rectangle(0, 256, 60, 60),
            bounds.X, bounds.Y, bounds.Width, bounds.Height, tint, 0.5f, drawShadow: false);

    private static void Text(SpriteBatch batch, string text, Vector2 position, SpriteFont? font = null,
        Color? color = null, float scale = 1f) =>
        Utility.drawTextWithShadow(batch, text, font ?? Game1.smallFont, position, color ?? Game1.textColor, scale);
}
