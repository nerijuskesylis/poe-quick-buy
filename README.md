# PoE Quick Buy

Saved Path of Exile 2 trade searches with a one-click "Travel to Hideout" for the cheapest instant-buyout listing.

## Download

[PoeQuickBuy.exe](https://github.com/nerijuskesylis/poe-quick-buy/releases/latest/download/PoeQuickBuy.exe)

Requirements (Windows 10/11):
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64)
- Microsoft Edge WebView2 Runtime (already installed on most Windows systems)

## Usage

1. **Prisijungti** – log in to pathofexile.com in the built-in browser (the login is kept).
2. Paste a trade2 search link and press **Pridėti**. Double-click the name to rename it; set **Maks. (ex)** as an optional price cap (0 = no limit).
3. **Pirkti pigiausią** – the app opens the results sorted by price in a hidden browser and presses the site's own "Travel to Hideout" on the cheapest listing. Sold listings are skipped; "in demand" listings are retried; success is checked in the game's `Client.txt`.
4. **Overlay** – shows the search as a small always-on-top button over the game. Left click buys, drag (left or right mouse button) moves it. Border: orange = buying, green = travelled, red = failed.

One click = one travel attempt. No live search, no auto-buying.

Data: `%APPDATA%\PoeQuickBuy\searches.json`, browser profile and log in `%LOCALAPPDATA%\PoeQuickBuy\`.

## Build

```
dotnet publish -c Release -o publish
```
