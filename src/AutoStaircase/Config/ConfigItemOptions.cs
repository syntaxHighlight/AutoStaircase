using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Menus;

namespace AutoStaircase;

internal sealed class ConfigItemOptions
{
    private readonly IModHelper helper;
    private readonly IManifest manifest;
    private readonly IGenericModConfigMenuApi api;
    private readonly ConfigItemCatalog catalog;
    private readonly MonsterIcons monsterIcons;
    private readonly PerScreen<List<(Rectangle Bounds, Action<IClickableMenu> Open)>> links = new(() => []);
    private readonly PerScreen<(ConfigItemPicker Menu, IClickableMenu? TitleParent)?> picker = new();
    private readonly PerScreen<ReplacingTextBox?> focusedText = new();

    internal ConfigItemOptions(IModHelper helper, IManifest manifest, IGenericModConfigMenuApi api)
    {
        this.helper = helper;
        this.manifest = manifest;
        this.api = api;
        catalog = new ConfigItemCatalog(helper);
        monsterIcons = new MonsterIcons(helper);
        helper.Events.Display.Rendering += (_, _) => links.Value.Clear();
        helper.Events.Input.ButtonPressed += OnButtonPressed;
        helper.Events.GameLoop.UpdateTicking += (_, _) =>
        {
            if (picker.Value is { } open && ActiveMenu() != open.Menu)
            {
                open.Menu.ReleaseKeyboard();
                open.TitleParent?.RemoveDependency();
                picker.Value = null;
            }
        };
    }

    internal void AddText(Func<string> name, Func<string> tooltip, Func<string> get, Action<string> save, int limit = -1)
    {
        var draft = new PerScreen<ReplacingTextBox?>();
        api.AddComplexOption(manifest, name, Draw, tooltip,
            beforeMenuOpened: Reset, beforeSave: Save, afterSave: Reset,
            afterReset: Reset, beforeMenuClosed: Reset, height: () => 48);

        void Draw(SpriteBatch batch, Vector2 position)
        {
            ReplacingTextBox box = draft.Value ??= new ReplacingTextBox(name(), get(), limit);
            box.X = (int)position.X;
            box.Y = (int)position.Y;
            box.Draw(batch);
            Link(batch, box.Bounds, _ =>
            {
                focusedText.Value = box;
                box.BeginEditing();
            });
        }

        void Save()
        {
            if (draft.Value is { } box)
                save(box.Text);
        }

        void Reset()
        {
            if (draft.Value is { } box && focusedText.Value == box)
                ReleaseTextFocus(box);
            draft.Value = null;
        }
    }

    internal void Add(ConfigItemKind kind, Func<string> name, Func<string> tooltip, Func<string[]> get, Action<string[]> set)
    {
        var draft = new PerScreen<string[]?>();
        AddDraftOption(name, tooltip, Draw, draft, set, height: 42);

        void Draw(SpriteBatch batch, Vector2 position)
        {
            string[] selected = draft.Value ?? get();
            string label = Translate(selected.Length == 0 ? "picker.choose" : "picker.edit");
            Rectangle button = ButtonBounds(position, label);
            ConfigItemPicker.DrawButton(batch, button, label);

            int available = Math.Min(5, Math.Max(0, (Game1.uiViewport.Width / 2 - button.Width - 76) / 36));
            int previewCount = Math.Min(available, selected.Length);
            int visible = 0;
            for (int i = 0; i < previewCount; i++)
            {
                var bounds = new Rectangle(button.Right + 10 + visible * 36, button.Y + 3, 34, 34);
                if (kind == ConfigItemKind.Monster)
                {
                    if (monsterIcons.Get(selected[i]) is not { } icon)
                        continue;
                    ConfigItemPicker.DrawIcon(batch, icon, bounds);
                }
                else
                    ConfigItemPicker.DrawIcon(batch, catalog.Resolve(kind, selected[i]), bounds);
                visible++;
            }

            if (selected.Length > visible)
            {
                SpriteTextAt(batch, $"+{selected.Length - visible}", button.Right + 10 + visible * 36, button.Y + 10);
            }

            Link(batch, button, parent => OpenPicker(parent, close =>
                new ConfigItemPicker(name(), kind, draft.Value ?? get(), selected => draft.Value = selected,
                    Translate, close, catalog, monsterIcons)));
        }
    }

    internal void AddItemValues(Func<string> name, Func<string> tooltip, Func<Dictionary<string, int?>> get,
        Action<Dictionary<string, int?>> set)
    {
        var draft = new PerScreen<Dictionary<string, int?>?>();
        AddDraftOption(name, tooltip, Draw, draft, set, height: 44);

        void Draw(SpriteBatch batch, Vector2 position)
        {
            Dictionary<string, int?> values = draft.Value ?? get();
            string label = Translate(values.Count == 0 ? "picker.choose" : "picker.edit");
            Rectangle button = ButtonBounds(position, label);
            ConfigItemPicker.DrawButton(batch, button, label);
            Link(batch, button, parent => OpenPicker(parent, close =>
                new ConfigItemPicker(name(), new Dictionary<string, int?>(draft.Value ?? get()), null, null,
                    changed => draft.Value = changed, Translate, close, catalog)));
        }
    }

    internal void AddItemPolicy(LootCatalogScene scene, Func<string> name, Func<string> tooltip, Func<Dictionary<string, ItemHandling>> get,
        Action<Dictionary<string, ItemHandling>> set)
    {
        var draft = new PerScreen<Dictionary<string, ItemHandling>?>();
        AddDraftOption(name, tooltip, Draw, draft, set, height: 44);

        void Draw(SpriteBatch batch, Vector2 position)
        {
            string label = Translate((draft.Value ?? get()).Count == 0 ? "picker.choose" : "picker.edit");
            Rectangle button = ButtonBounds(position, label);
            ConfigItemPicker.DrawButton(batch, button, label);
            Link(batch, button, parent => OpenPicker(parent, close =>
                new ConfigItemPicker(name(), scene, draft.Value ?? get(), changed => draft.Value = changed,
                    Translate, close, catalog)));
        }
    }

    internal void AddPrices(Func<string> name, Func<string> tooltip, Func<Dictionary<string, int>> get,
        Action<Dictionary<string, int>> set, string[] fixedItems)
    {
        var draft = new PerScreen<Dictionary<string, int>?>();
        AddDraftOption(name, tooltip, Draw, draft, set, height: 44);

        void Draw(SpriteBatch batch, Vector2 position)
        {
            string label = Translate("picker.edit");
            Rectangle button = ButtonBounds(position, label);
            ConfigItemPicker.DrawButton(batch, button, label);
            Link(batch, button, parent => OpenPicker(parent, close =>
                new ConfigItemPicker(name(), (draft.Value ?? get()).ToDictionary(entry => entry.Key, entry => (int?)entry.Value),
                    fixedItems, focus: null, values => draft.Value = values.ToDictionary(entry => entry.Key, entry => (int)entry.Value!),
                    Translate, close, catalog)));
        }
    }

    private void AddDraftOption<T>(Func<string> name, Func<string> tooltip, Action<SpriteBatch, Vector2> draw,
        PerScreen<T?> draft, Action<T> apply, int height) where T : class
    {
        api.AddComplexOption(manifest, name, draw, tooltip,
            beforeMenuOpened: Clear, beforeSave: Save, afterSave: Clear,
            afterReset: Clear, beforeMenuClosed: Clear, height: () => height);

        void Clear() => draft.Value = null;

        void Save()
        {
            if (draft.Value is { } value)
                apply(value);
        }
    }

    private void Link(SpriteBatch batch, Rectangle button, Action<IClickableMenu> open)
    {
        // GMCM 1.16 exposes the draw callback. Use its clipped bounds for mouse input.
        Rectangle bounds = Rectangle.Intersect(button, batch.GraphicsDevice.ScissorRectangle);
        if (!bounds.IsEmpty)
            links.Value.Add((bounds, open));
    }

    private void OpenPicker(IClickableMenu parent, Func<Action<ConfigItemPicker>, ConfigItemPicker> create)
    {
        bool onTitle = Game1.activeClickableMenu is TitleMenu;
        var originalViewport = new Rectangle(0, 0, Game1.uiViewport.Width, Game1.uiViewport.Height);
        ConfigItemPicker menu = create(Close);
        picker.Value = (menu, onTitle ? parent : null);
        if (onTitle)
        {
            parent.AddDependency();
            TitleMenu.subMenu = menu;
        }
        else
            parent.SetChildMenu(menu);
        Game1.playSound("bigSelect");

        void Close(ConfigItemPicker closing)
        {
            picker.Value = null;
            if (onTitle)
            {
                var viewport = new Rectangle(0, 0, Game1.uiViewport.Width, Game1.uiViewport.Height);
                if (viewport != originalViewport)
                    parent.gameWindowSizeChanged(originalViewport, viewport);
                TitleMenu.subMenu = parent;
                parent.RemoveDependency();
            }
            else
            {
                closing.exitThisMenuNoSound();
                if (Game1.options.SnappyMenus)
                    parent.snapCursorToCurrentSnappedComponent();
            }
        }
    }

    private void OnButtonPressed(object? sender, ButtonPressedEventArgs e)
    {
        IClickableMenu? active = ActiveMenu();
        if (active is ConfigItemPicker open && Game1.activeClickableMenu is TitleMenu
            && Game1.textEntry is null && e.Button == SButton.Escape)
        {
            // TitleMenu consumes its menu key instead of forwarding it to the submenu.
            helper.Input.Suppress(e.Button);
            open.Cancel();
            return;
        }

        if (e.Button == SButton.Escape && Game1.textEntry is null && focusedText.Value is { Selected: true } focusedBox)
        {
            helper.Input.Suppress(e.Button);
            ReleaseTextFocus(focusedBox);
            return;
        }

        if (e.Button is not (SButton.MouseLeft or SButton.ControllerA) || helper.Input.IsSuppressed(e.Button)
            || Game1.overlayMenu is not null || Game1.textEntry is not null
            || active is null || !api.TryGetCurrentMenu(out IManifest mod, out _) || mod?.UniqueID != manifest.UniqueID)
            return;

        Point mouse = Game1.getMousePosition(ui_scale: true);
        if (focusedText.Value is { } box && !box.Bounds.Contains(mouse))
            ReleaseTextFocus(box);
        foreach (var link in links.Value)
        {
            if (!link.Bounds.Contains(mouse))
                continue;

            helper.Input.Suppress(e.Button);
            link.Open(active);
            links.Value.Clear();
            return;
        }
    }

    private void ReleaseTextFocus(ReplacingTextBox box)
    {
        box.Selected = false;
        focusedText.Value = null;
    }

    private string Translate(string key) => helper.Translation.Get(key);

    private static Rectangle ButtonBounds(Vector2 position, string label) =>
        new((int)position.X, (int)position.Y, ConfigItemPicker.MeasureButtonWidth(label, 96), 40);

    private static void SpriteTextAt(SpriteBatch batch, string text, int x, int y) =>
        Utility.drawTextWithShadow(batch, text, Game1.smallFont, new Vector2(x, y), Game1.textColor);

    internal static IClickableMenu? ActiveMenu()
    {
        if (Game1.activeClickableMenu is TitleMenu)
            return TitleMenu.subMenu;

        IClickableMenu? menu = Game1.activeClickableMenu;
        while (menu?.GetChildMenu() is { } child)
            menu = child;
        return menu;
    }

    private sealed class ReplacingTextBox : TextBox
    {
        private bool replaceOnInput;

        internal ReplacingTextBox(string name, string text, int limit)
            : base(Game1.content.Load<Texture2D>("LooseSprites\\textBox"), null, Game1.smallFont, Game1.textColor)
        {
            TitleText = name;
            Text = text;
            Width = 192;
            Height = 48;
            textLimit = limit;
            OnEnterPressed += box => box.Selected = false;
        }

        internal Rectangle Bounds => new(X, Y, Width, Height);

        internal void BeginEditing()
        {
            if (!Selected)
            {
                replaceOnInput = true;
                SelectMe();
            }
        }

        public override void RecieveTextInput(char inputChar)
        {
            ReplaceOnFirstInput();
            base.RecieveTextInput(inputChar);
        }

        public override void RecieveTextInput(string text)
        {
            ReplaceOnFirstInput();
            base.RecieveTextInput(text);
        }

        public override void RecieveCommandInput(char command)
        {
            if (command == '\b')
                ReplaceOnFirstInput();
            base.RecieveCommandInput(command);
        }

        private void ReplaceOnFirstInput()
        {
            if (replaceOnInput)
            {
                Text = "";
                replaceOnInput = false;
            }
        }
    }
}
