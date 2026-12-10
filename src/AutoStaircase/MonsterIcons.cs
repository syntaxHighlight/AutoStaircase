using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewValley;

namespace AutoStaircase;

internal sealed class MonsterIcons
{
    internal readonly record struct Icon(Texture2D Texture, Rectangle Source, Color Tint);

    private readonly Dictionary<string, Icon?> icons = new(StringComparer.Ordinal);

    internal MonsterIcons(IModHelper helper)
    {
        helper.Events.Content.AssetsInvalidated += (_, e) =>
        {
            if (e.NamesWithoutLocale.Any(name => name.StartsWith("Characters/Monsters/")))
                icons.Clear();
        };
    }

    internal Icon? Get(string id)
    {
        if (!icons.TryGetValue(id, out Icon? icon))
        {
            icon = Load(id);
            icons.Add(id, icon);
        }
        return icon;
    }

    private static Icon? Load(string id)
    {
        // Match the vanilla sprite sheets, including variants that share a texture.
        string asset = id switch
        {
            "Frost Jelly" or "Sludge" or "Prismatic Slime" => "Green Slime",
            "Skeleton Warrior" => "Skeleton",
            _ => id
        };
        Rectangle source = asset switch
        {
            // Use emerged poses for burrowing or submerged monsters.
            "Duggy" or "Magma Duggy" => new Rectangle(48, 28, 16, 20),
            "Lava Lurk" => new Rectangle(16, 16, 16, 16),
            "Big Slime" or "Pepper Rex" or "Serpent" or "Royal Serpent" or "Shadow Sniper" or "Spider" => new Rectangle(0, 0, 32, 32),
            "Blue Squid" => new Rectangle(0, 0, 24, 24),
            "Mummy" or "Skeleton" or "Skeleton Mage" or "Shadow Brute" => new Rectangle(0, 0, 16, 32),
            "Rock Crab" or "Lava Crab" or "Iridium Crab" or "Truffle Crab" or "Stick Bug" or "False Magma Cap" => new Rectangle(16, 0, 16, 24),
            "Green Slime" or "Tiger Slime" or "Grub" or "Fly" or "Stone Golem" or "Wilderness Golem" or "Iridium Golem"
                or "Ghost" or "Carbon Ghost" or "Putrid Ghost" or "Dust Spirit" or "Shadow Shaman" => new Rectangle(0, 0, 16, 24),
            "Bat" or "Frost Bat" or "Lava Bat" or "Iridium Bat" => new Rectangle(16, 0, 16, 24),
            "Haunted Skull" or "Bug" or "Armored Bug" or "Assassin Bug" or "Metal Head" or "Squid Kid"
                or "Hot Head" or "Magma Sprite" or "Magma Sparker" or "Dwarvish Sentry" => new Rectangle(0, 0, 16, 16),
            _ => Rectangle.Empty
        };
        if (source.IsEmpty)
            return null;

        try
        {
            Texture2D texture = Game1.content.Load<Texture2D>($"Characters/Monsters/{asset}");
            if (!texture.Bounds.Contains(source))
                return null;

            Color tint = id switch
            {
                "Green Slime" or "Big Slime" => new Color(84, 216, 60),
                "Frost Jelly" => new Color(88, 190, 245),
                "Sludge" => Color.BlueViolet,
                "Prismatic Slime" => Color.HotPink,
                _ => Color.White
            };
            return new Icon(texture, source, tint);
        }
        catch (ContentLoadException)
        {
            return null;
        }
    }
}
