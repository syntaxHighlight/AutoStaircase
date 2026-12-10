using System.Globalization;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.GameData.Objects;
using StardewValley.GameData.Weapons;
using StardewValley.ItemTypeDefinitions;
using StardewValley.Menus;

namespace AutoStaircase;

internal enum ConfigItemKind { Loot, Healing, BuffFood, BuffDrink, Weapon, DebuffRemedy, Monster }

internal sealed class ConfigItemPicker : IClickableMenu
{
    private const int SlotSize = 52;
    private const int SlotStep = 56;
    private const int CategoryTabHeight = 34;
    private const int CategoryTabGap = 4;
    private const int PolicyTabsHeight = 38;
    private static readonly ItemHandling[] PolicyRoles = [ItemHandling.Target, ItemHandling.Priority, ItemHandling.Discard];
    private sealed record CatalogItem(string Id, string Name, ConfigItemCategory Category, ParsedItemData? Data = null,
        bool CanTarget = false, bool CanDiscard = false);
    private readonly record struct CategoryTab(ConfigItemCategory Category, string Label, string Name, Rectangle Bounds);

    private sealed class ItemPolicyDraft(LootCatalogScene scene, Dictionary<string, ItemHandling> current,
        Action<Dictionary<string, ItemHandling>> apply)
    {
        internal LootCatalogScene Scene { get; } = scene;
        internal readonly Dictionary<ItemHandling, List<string>> Items = PolicyRoles.ToDictionary(role => role,
            role => current.Where(entry => MiningItemPolicy.Includes(entry.Value, role)).Select(entry => entry.Key).ToList());

        internal void Add(string id, ItemHandling role)
        {
            if (role == ItemHandling.Discard)
            {
                Items[ItemHandling.Target].Remove(id);
                Items[ItemHandling.Priority].Remove(id);
            }
            else
                Items[ItemHandling.Discard].Remove(id);
            Items[role].Add(id);
        }

        internal bool CanAddInBulk(string id, ItemHandling role) => !Items[role].Contains(id)
            && (role == ItemHandling.Discard
                ? !Items[ItemHandling.Target].Contains(id) && !Items[ItemHandling.Priority].Contains(id)
                : !Items[ItemHandling.Discard].Contains(id));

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
    }

    private readonly string title;
    private readonly ConfigItemKind kind;
    private List<string> selected;
    private readonly Action apply;
    private readonly Func<string, string> translate;
    private readonly Action<ConfigItemPicker> close;
    private readonly CatalogItem[] catalog;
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
    private ItemHandling activeRole = ItemHandling.Target;
    private CatalogItem[] matches;
    private ConfigItemCategory category;
    private string query = "";
    private Point viewport;
    private int columns;
    private int slotWidth = SlotSize;
    private int rows;
    private int resultsRow;
    private int selectedPage;
    private int focused = -1;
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

    internal ConfigItemPicker(string title, ConfigItemKind kind, string[] current, Action<string[]> apply,
        Func<string, string> translate, Action<ConfigItemPicker> close, MonsterIcons monsterIcons)
        : this(title, kind, current, selection => apply(selection.ToArray()), translate, close, null, false,
            monsterIcons: monsterIcons)
    {
    }

    internal ConfigItemPicker(string title, Dictionary<string, int?> prices, string[]? fixedItems, string? focus,
        Action<Dictionary<string, int?>> apply, Func<string, string> translate, Action<ConfigItemPicker> close)
        : this(title, ConfigItemKind.Loot, fixedItems ?? prices.Keys.ToArray(), _ => apply(prices),
            translate, close, prices, fixedItems is not null)
    {
        if (focus is not null)
            Focus(selected.IndexOf(focus));
        else if (selected.Count > 0)
            Focus(0);
    }

    internal ConfigItemPicker(string title, LootCatalogScene scene, Dictionary<string, ItemHandling> current,
        Action<Dictionary<string, ItemHandling>> apply, Func<string, string> translate, Action<ConfigItemPicker> close)
        : this(title, new ItemPolicyDraft(scene, current, apply), translate, close)
    {
    }

    private ConfigItemPicker(string title, ItemPolicyDraft policy, Func<string, string> translate, Action<ConfigItemPicker> close)
        : this(title, ConfigItemKind.Loot, [], _ => policy.Apply(), translate, close, null, false, policy)
    {
    }

    private ConfigItemPicker(string title, ConfigItemKind kind, string[] current, Action<List<string>> apply,
        Func<string, string> translate, Action<ConfigItemPicker> close, Dictionary<string, int?>? prices, bool fixedPrices,
        ItemPolicyDraft? policy = null, MonsterIcons? monsterIcons = null)
    {
        this.title = title;
        this.kind = kind;
        this.policy = policy;
        this.monsterIcons = monsterIcons;
        selected = policy is null ? [.. current] : policy.Items[activeRole];
        this.apply = () => apply(selected);
        this.translate = translate;
        this.close = close;
        this.prices = prices;
        this.fixedPrices = fixedPrices;
        CultureInfo culture = LocalizedContentManager.CurrentLanguageCode == LocalizedContentManager.LanguageCode.mod
            ? Game1.content.CurrentCulture : CultureInfo.GetCultureInfo(LocalizedContentManager.CurrentLanguageString);
        nameComparison = culture.CompareInfo;
        IEnumerable<CatalogItem> entries;
        if (kind == ConfigItemKind.Monster)
        {
            monsterNames = MineMonsterLoot.GetMonsterNames(current);
            entries = monsterNames.Select(entry => new CatalogItem(entry.Key, entry.Value, ConfigItemCategory.All));
        }
        else
        {
            IEnumerable<string> ids = policy is null ? CandidateIds(kind) : MineNaturalLoot.GetItemIds(policy.Scene)
                .Concat(MineMonsterLoot.GetItemIds(policy.Scene))
                .Concat(policy.Items.Values.SelectMany(items => items))
                .Distinct(StringComparer.Ordinal);
            entries = fixedPrices ? [] : ids.Select(id => ItemRegistry.GetData(id)).OfType<ParsedItemData>()
                .Where(data => !data.IsErrorItem && (policy is not null || IsEligible(kind, data)))
                .Select(data => new CatalogItem(data.QualifiedItemId, data.DisplayName, ConfigItemCategories.Get(data), data,
                    policy is not null && CanTrackHarvest(data.QualifiedItemId), policy is not null && IsCleanupCandidate(data)));
        }
        catalog = entries
            .OrderBy(entry => entry.Category)
            .ThenBy(entry => entry.Name, StringComparer.Create(culture, ignoreCase: true))
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .ToArray();
        categories = [ConfigItemCategory.All, .. catalog.Select(entry => entry.Category).Where(value => value != ConfigItemCategory.All).Distinct()];
        categoryTabs = categories.Length > 1 ? new CategoryTab[categories.Length] : [];
        category = policy is { Scene: not LootCatalogScene.Volcano } && categoryTabs.Length > 0
            ? categories[1] : ConfigItemCategory.All;
        matches = catalog;
        FilterResults();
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
    }

    private int SelectedStart => selectedPage * columns;
    private int SelectedCount => Math.Min(columns, selected.Count - SelectedStart);
    private int LastSelectedPage => Math.Max(0, (selected.Count - 1) / columns);
    private int ResultCount => Math.Min(columns * rows, matches.Length - resultsRow * columns);
    private int LastResultRow => Math.Max(0, (matches.Length + columns - 1) / columns - rows);
    private bool IsOrdered => prices is null && (policy is null || activeRole == ItemHandling.Discard);
    private string PriceAction => translate(fixedPrices ? "prices.reset" : "prices.delete");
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
        if (cancel.Contains(point))
        {
            Close();
            return;
        }
        if (prices is not null && focused >= 0 && remove.Contains(point))
        {
            ReleaseKeyboard();
            RemoveFocused();
            return;
        }
        if (amount is not null && focused >= 0 && amountBounds.Contains(point))
        {
            ReleaseKeyboard();
            amount.Update();
            return;
        }
        if (LastSelectedPage > 0 && (selectedPrev.Contains(point) || selectedNext.Contains(point)))
        {
            ScrollSelected(selectedPrev.Contains(point) ? -1 : 1);
            return;
        }
        if (!SaveAmount())
            return;
        ReleaseKeyboard();
        if (policy is not null)
        {
            for (int i = 0; i < PolicyRoles.Length; i++)
            {
                if (!RoleTab(i).Contains(point) || activeRole == PolicyRoles[i])
                    continue;
                activeRole = PolicyRoles[i];
                selected = policy.Items[activeRole];
                selectedPage = 0;
                Focus(-1);
                Game1.playSound("shwip");
                return;
            }
        }
        if (!fixedPrices && searchBounds.Contains(point))
        {
            search.Update();
            return;
        }
        foreach (CategoryTab tab in categoryTabs)
        {
            if (!CategoryBounds(tab).Contains(point))
                continue;
            category = tab.Category;
            FilterResults();
            return;
        }
        if (CanSelectCategory && selectCategory.Contains(point))
        {
            ChooseCategory();
            return;
        }

        if (done.Contains(point))
        {
            apply();
            Close();
            return;
        }
        if (resultPrev.Contains(point))
            ScrollResults(-rows);
        else if (resultNext.Contains(point))
            ScrollResults(rows);
        else if (focused >= 0 && remove.Contains(point))
            RemoveFocused();
        else if (focused >= 0 && IsOrdered && moveEarlier.Contains(point))
            Move(-1);
        else if (focused >= 0 && IsOrdered && moveLater.Contains(point))
            Move(1);
        else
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
                CatalogItem entry = matches[resultsRow * columns + i];
                if (CanChoose(entry))
                    Choose(entry.Id);
                return;
            }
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
        if (button == Buttons.B)
            Cancel();
    }

    public override bool overrideSnappyMenuCursorMovementBan() => true;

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
        Text(batch, Fit(title, panel.Width - 64, Game1.dialogueFont), new Vector2(panel.X + 32, panel.Y + 18), Game1.dialogueFont);
        if (policy is not null)
        {
            for (int i = 0; i < PolicyRoles.Length; i++)
            {
                ItemHandling role = PolicyRoles[i];
                Rectangle tab = RoleTab(i);
                string fullLabel = $"{RoleName(role)} ({policy.Items[role].Count})";
                string label = Fit(fullLabel, tab.Width - 16);
                DrawButton(batch, tab, label, selected: activeRole == role);
                if (label != fullLabel && tab.Contains(mouse))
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

        string selectionLabel = selected.Count == 0 ? translate("picker.selected")
            : string.Format(translate("picker.selected-range"), SelectedStart + 1, SelectedStart + SelectedCount, selected.Count);
        Text(batch, Fit(selectionLabel, selectedArea.Width), selectedArea.Location.ToVector2());
        for (int i = 0; i < SelectedCount; i++)
        {
            int index = SelectedStart + i;
            string id = selected[index];
            ParsedItemData? data = ResolveSelection(id);
            Rectangle slot = SelectedSlot(i);
            DrawChoice(batch, slot, id, data, index == focused || slot.Contains(mouse), order: index + 1);
            if (IsOrdered && monsterNames is null)
                Text(batch, (index + 1).ToString(), new Vector2(slot.X + 2, slot.Y + 1), scale: 0.7f);
            if (slot.Contains(mouse))
                hover = Describe(data, id);
        }

        DrawPager(batch, selectedPrev, selectedNext, selectedPage > 0, selectedPage < LastSelectedPage);
        if (focused >= 0)
        {
            string id = selected[focused];
            int availableWidth = (amount is not null ? amountBounds.X : IsOrdered ? moveEarlier.X : remove.X) - panel.X - 46;
            string name = monsterNames?[id] ?? ResolveSelection(id)?.DisplayName ?? (prices is null ? id : translate("prices.unknown"));
            Text(batch, Fit(name, availableWidth), new Vector2(panel.X + 32, remove.Y + 7));
            if (amount is not null)
            {
                amount.Draw(batch);
                if (amount.Text.Length == 0 && !amount.Selected)
                    Text(batch, EmptyAmountLabel, new Vector2(amount.X + 10, amount.Y + 7), color: Color.SaddleBrown);
                if (amount.Text.Length > 0)
                    Text(batch, "g", new Vector2(amountBounds.Right + 5, amount.Y + 7));
                DrawButton(batch, remove, PriceAction);
                if (!fixedPrices && amountBounds.Contains(mouse))
                    hover = translate("prices.amount-help");
            }
            else if (IsOrdered)
            {
                DrawButton(batch, moveEarlier, "<", focused > 0);
                DrawButton(batch, moveLater, ">", focused + 1 < selected.Count);
                if (moveEarlier.Contains(mouse))
                    hover = translate("picker.move-left");
                else if (moveLater.Contains(mouse))
                    hover = translate("picker.move-right");
            }
            if (prices is null)
            {
                DrawButton(batch, remove, "X");
                if (remove.Contains(mouse))
                    hover = translate("picker.remove");
            }
        }
        else if (selected.Count == 0)
            Text(batch, translate("picker.empty"), new Vector2(panel.X + 36, selectedPrev.Y + 12));

        for (int i = 0; i < ResultCount; i++)
        {
            CatalogItem entry = matches[resultsRow * columns + i];
            Rectangle slot = ResultSlot(i);
            bool checkedItem = FindSelected(entry.Id) >= 0;
            bool eligible = CanChoose(entry);
            DrawChoice(batch, slot, entry.Id, entry.Data, checkedItem || slot.Contains(mouse), eligible);
            if (slot.Contains(mouse))
                hover = Describe(entry.Data, entry.Id) + (eligible ? "" : $"\n{translate(activeRole == ItemHandling.Target ? "policy.cannot-target" : "policy.cannot-discard")}");
        }
        if (!fixedPrices && matches.Length == 0)
            Text(batch, translate("picker.no-results"), new Vector2(panel.X + 36, resultPrev.Y + 9));

        DrawPager(batch, resultPrev, resultNext, resultsRow > 0, resultsRow < LastResultRow);
        DrawButton(batch, cancel, translate("picker.cancel"));
        DrawButton(batch, done, translate("picker.apply"));
        if (CanSelectCategory)
        {
            DrawButton(batch, selectCategory, Fit(translate("picker.select-category"), selectCategory.Width - 16));
            if (selectCategory.Contains(mouse))
                hover = translate("picker.select-category-help");
        }
        if (invalidAmount)
            Text(batch, Fit(string.Format(translate("prices.invalid"), ModConfig.MaximumGold), cancel.X - panel.X - 42),
                new Vector2(panel.X + 32, done.Y + 9), color: Color.DarkRed);
        if (hover is not null)
            drawHoverText(batch, hover, Game1.smallFont);
        drawMouse(batch);
    }

    private ParsedItemData? ResolveSelection(string id) =>
        monsterNames is null && (prices is null || ItemRegistry.IsQualifiedItemId(id)) ? Resolve(kind, id) : null;

    internal static ParsedItemData? Resolve(ConfigItemKind kind, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        id = id.Trim();
        if (!ItemRegistry.IsQualifiedItemId(id) && kind != ConfigItemKind.Loot)
            id = TypePrefix(kind) + id;
        ParsedItemData? data = ItemRegistry.GetData(id);
        return data is { IsErrorItem: false } ? data : null;
    }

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

    private static string TypePrefix(ConfigItemKind kind) =>
        kind == ConfigItemKind.Weapon ? ItemRegistry.type_weapon : ItemRegistry.type_object;

    private static IEnumerable<string> CandidateIds(ConfigItemKind kind) =>
        ItemRegistry.ItemTypes.Where(type => kind == ConfigItemKind.Loot || type.Identifier == TypePrefix(kind))
            .SelectMany(type => type.GetAllIds().Select(id => type.Identifier + id));

    private static bool IsEligible(ConfigItemKind kind, ParsedItemData data)
    {
        if (kind == ConfigItemKind.Loot)
            return true;
        if (kind == ConfigItemKind.Weapon)
            return data.ItemId is "32" or "33" or "34" || data.RawData is WeaponData { MaxDamage: > 0 };
        if (data.RawData is not ObjectData { Edibility: >= 0 } obj)
            return false;

        if (kind == ConfigItemKind.Healing)
            return ItemRegistry.Create(data.QualifiedItemId).healthRecoveredOnConsumption() > 0;
        if (kind == ConfigItemKind.DebuffRemedy)
            return ItemContextTagManager.GetBaseContextTags(data.QualifiedItemId).Contains(Survival.NauseaRemedyTag);

        bool drink = kind == ConfigItemKind.BuffDrink;
        return obj.IsDrink == drink && obj.Buffs is { Count: > 0 }
            && StardewValley.Object.TryCreateBuffsFromData(obj, data.InternalName, data.DisplayName)
                .Any(buff => buff.id == (drink ? "drink" : "food") && buff.millisecondsDuration is > 0 or Buff.ENDLESS);
    }

    private static bool IsCleanupCandidate(ParsedItemData data)
    {
        if (!data.QualifiedItemId.StartsWith(ItemRegistry.type_object, StringComparison.Ordinal)
            || data.RawData is not ObjectData { CanBeTrashed: true, Type: not ("Quest" or "Litter"), Category: not StardewValley.Object.litterCategory }
            || Mining.BlastItemIds.Contains(data.QualifiedItemId))
            return false;

        // Exclude tokens consumed on pickup, plus map markers and fixtures.
        if (!CanTrackHarvest(data.QualifiedItemId) || data.ItemId is "449" or "590" or "SeedSpot")
            return false;

        // The registry creates subclasses for these IDs or tags, which inventory cleanup doesn't handle.
        if (data.ItemId is "801" or "812")
            return false;

        var tags = ItemContextTagManager.GetBaseContextTags(data.QualifiedItemId);
        return !tags.Contains("item_type_ring") && !tags.Contains("torch_item");
    }

    internal static bool CanTrackHarvest(string id) =>
        id is not ("(O)73" or "(O)102" or "(O)434" or "(O)858" or "(O)930" or "(O)GoldCoin");

    private void Layout()
    {
        int selectedAnchor = focused >= 0 ? focused : SelectedStart;
        viewport = new Point(Game1.uiViewport.Width, Game1.uiViewport.Height);
        int width = Math.Min(896, viewport.X - 16);
        int policySpace = policy is null ? 0 : PolicyTabsHeight;
        int priceSpacing = prices is not null ? 8 : 0;
        int categorySpace = LayoutCategoryTabs(width - 64);
        int menuSpace = 302 + priceSpacing + policySpace + categorySpace;
        rows = fixedPrices ? 0 : Math.Clamp((viewport.Y - 16 - menuSpace) / SlotStep, 1, 6);
        int height = fixedPrices ? 279 : rows * SlotStep + menuSpace;
        panel = new Rectangle((viewport.X - width) / 2, (viewport.Y - height) / 2, width, height);
        slotWidth = monsterNames is null ? SlotSize : Math.Clamp(width - 124, SlotSize, 240);
        columns = Math.Max(1, (width - 124) / SlotStride);
        selectedPage = Math.Min(selectedAnchor / columns, LastSelectedPage);
        int controlsX = panel.Right - 76;
        searchBounds = new Rectangle(panel.X + 32, panel.Y + 184 + priceSpacing + policySpace, panel.Width - 64, 40);
        search.X = searchBounds.X;
        search.Y = searchBounds.Y;
        search.Width = searchBounds.Width;
        search.Height = searchBounds.Height;
        selectedPrev = new Rectangle(controlsX, panel.Y + (fixedPrices ? 100 : 96 + policySpace), 44, SlotSize / 2);
        selectedNext = selectedPrev with { Y = selectedPrev.Bottom };
        selectedArea = new Rectangle(panel.X + 32, selectedPrev.Y - 30, panel.Width - 64, SlotSize + 30);
        resultPrev = new Rectangle(controlsX, searchBounds.Bottom + CategoryTabGap + categorySpace, 44, 28);
        resultNext = resultPrev with { Y = resultPrev.Y + 28 };
        remove = new Rectangle(controlsX, selectedNext.Bottom + 2, 44, 32);
        if (amount is not null)
        {
            int actionWidth = (int)Game1.smallFont.MeasureString(PriceAction).X + 24;
            remove = new Rectangle(panel.Right - 32 - actionWidth, remove.Y, actionWidth, 40);
            int amountWidth = Math.Max(120, (int)Game1.smallFont.MeasureString(ModConfig.MaximumGold.ToString(CultureInfo.InvariantCulture)).X + 24);
            amountBounds = new Rectangle(remove.X - 32 - amountWidth, remove.Y, amountWidth, 40);
            amount.X = amountBounds.X;
            amount.Y = amountBounds.Y;
            amount.Width = amountBounds.Width;
            amount.Height = amountBounds.Height;
        }
        moveEarlier = remove with { X = remove.X - 94 };
        moveLater = remove with { X = remove.X - 47 };
        done = new Rectangle(panel.Right - 140, panel.Bottom - 60, 108, 40);
        cancel = done with { X = done.X - 120 };
        selectCategory = new Rectangle(panel.X + 32, done.Y, Math.Min(260, cancel.X - panel.X - 40), done.Height);
        ScrollResults(0);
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
        return FitTabs((availableWidth + CategoryTabGap) / columnsPerRow - CategoryTabGap);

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
        return new Rectangle(panel.X + 32 + index * width, panel.Y + 60, width - 4, 34);
    }

    private Rectangle ResultSlot(int index) => new(panel.X + 32 + index % columns * SlotStride,
        resultPrev.Y + index / columns * SlotStep, slotWidth, SlotSize);

    private void ScrollSelected(int by)
    {
        int page = Math.Clamp(selectedPage + by, 0, LastSelectedPage);
        if (page == selectedPage || !SaveAmount())
            return;

        ReleaseKeyboard();
        selectedPage = page;
        Focus(-1);
    }

    private void ScrollResults(int by) => resultsRow = Math.Clamp(resultsRow + by, 0, LastResultRow);

    private string CategoryName(ConfigItemCategory value) => translate($"picker.category.{value.ToString().ToLowerInvariant()}");

    private void FilterResults()
    {
        matches = query.Length == 0 && category == ConfigItemCategory.All ? catalog : catalog.Where(entry =>
            (category == ConfigItemCategory.All || entry.Category == category) && (query.Length == 0
                || nameComparison.IndexOf(entry.Name, query, CompareOptions.IgnoreCase) >= 0
                || entry.Data?.InternalName.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || entry.Id.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        resultsRow = 0;
    }

    private int FindSelected(string id) => prices is null && policy is null
        ? selected.FindIndex(existing => ModConfig.ItemMatches(existing, id)) : selected.IndexOf(id);

    private bool CanChoose(CatalogItem entry) => policy is null || activeRole switch
    {
        ItemHandling.Target => entry.CanTarget,
        ItemHandling.Discard => entry.CanDiscard,
        _ => true
    };

    private void ChooseCategory()
    {
        int firstAdded = selected.Count;
        foreach (CatalogItem entry in catalog)
        {
            string id = entry.Id;
            if (entry.Category == category && CanChoose(entry)
                && (policy is null ? FindSelected(id) < 0 : policy.CanAddInBulk(id, activeRole)))
                selected.Add(id);
        }
        if (selected.Count > firstAdded)
        {
            Focus(firstAdded);
            Game1.playSound("coin");
        }
    }

    private void Choose(string id)
    {
        int index = FindSelected(id);
        if (index < 0)
        {
            index = selected.Count;
            if (policy is not null)
                policy.Add(id, activeRole);
            else
                selected.Add(id);
            prices?.Add(id, null);
            Game1.playSound("coin");
        }
        Focus(index);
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
        Game1.playSound("shwip");
    }

    private void RemoveFocused()
    {
        prices?.Remove(selected[focused]);
        if (!fixedPrices)
            selected.RemoveAt(focused);
        Focus(Math.Min(focused, selected.Count - 1));
        Game1.playSound("bigDeSelect");
    }

    private void Focus(int index)
    {
        focused = index;
        selectedPage = index >= 0 ? index / columns : Math.Min(selectedPage, LastSelectedPage);
        if (amount is not null)
        {
            originalAmount = index >= 0 && prices!.GetValueOrDefault(selected[index]) is int value
                ? value.ToString(CultureInfo.InvariantCulture) : "";
            amount.Text = originalAmount;
            invalidAmount = false;
        }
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
            string roleLabels = string.Join(" · ", PolicyRoles.Where(role => policy.Items[role].Contains(id)).Select(RoleName));
            string label = data is null ? id : $"{data.DisplayName}\n{data.QualifiedItemId}";
            return $"{label}\n{(roleLabels.Length == 0 ? translate("policy.normal") : roleLabels)}";
        }
        if (prices is null)
            return data is null ? id : $"{data.DisplayName}\n{data.QualifiedItemId}";

        string name = data?.DisplayName ?? $"{translate("prices.unknown")}\n{id}";
        if (!prices.TryGetValue(id, out int? amount) && !fixedPrices)
            return $"{name}\n{translate("prices.add")}";

        string value = amount is int gold ? $"{gold} g" : EmptyAmountLabel;
        return $"{name}\n{value}";
    }

    private string EmptyAmountLabel => translate(fixedPrices ? "prices.default" : "prices.auto");

    private string RoleName(ItemHandling role) => translate($"policy.{role.ToString().ToLowerInvariant()}");

    internal static string Fit(string text, int width, SpriteFont? font = null)
    {
        font ??= Game1.smallFont;
        int end = text.Length;
        while (end > 0 && font.MeasureString(text[..end] + (end == text.Length ? "" : "...")).X > width)
            end--;
        return end == text.Length ? text : text[..end] + "...";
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
        bool eligible = true, int order = 0)
    {
        if (monsterNames is null)
        {
            DrawSlot(batch, cell, data, highlighted, eligible);
            return;
        }

        string name = monsterNames[id];
        string label = order > 0 ? $"{order}. {name}" : name;
        if (cell.Width < 96 || monsterIcons!.Get(id) is not { } icon)
        {
            DrawButton(batch, cell, Fit(label, cell.Width - 16), selected: highlighted);
            return;
        }

        Box(batch, cell, highlighted ? Color.Gold : Color.White);
        var iconBounds = new Rectangle(cell.X + 6, cell.Y + 6, 40, 40);
        DrawIcon(batch, icon, iconBounds);
        label = Fit(label, cell.Right - iconBounds.Right - 14);
        Text(batch, label, new Vector2(iconBounds.Right + 6, cell.Center.Y - Game1.smallFont.MeasureString(label).Y / 2));
    }

    private static void Box(SpriteBatch batch, Rectangle bounds, Color tint) =>
        drawTextureBox(batch, Game1.menuTexture, new Rectangle(0, 256, 60, 60),
            bounds.X, bounds.Y, bounds.Width, bounds.Height, tint, 0.5f, drawShadow: false);

    private static void Text(SpriteBatch batch, string text, Vector2 position, SpriteFont? font = null,
        Color? color = null, float scale = 1f) =>
        Utility.drawTextWithShadow(batch, text, font ?? Game1.smallFont, position, color ?? Game1.textColor, scale);
}
