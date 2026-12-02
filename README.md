# 🏠 Tyresö Apartment Watch

Dark-mode **ASP.NET Core Blazor (.NET 10)** website for monitoring apartments listed by [Tyresö Bostadsförmedling](https://www.bostadtyreso.se/ledigt/lagenhet). Stores dated JSON snapshots and caches listing photographs on local disk. No SQL database.

![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Blazor](https://img.shields.io/badge/Blazor-Interactive%20Server-7C3AED)
![Storage](https://img.shields.io/badge/Storage-JSON-238636)
![Theme](https://img.shields.io/badge/Theme-Dark-161b22)

![alt text](https://github.com/1x4x/22-walter-apartment-watch/blob/main/apartmentwatch-1.png)

## ✨ Features

- 🌙 GitHub-inspired dark mode, with purple accents and responsive apartment cards.
- 🏘️ Downloads apartment details from the public listing pages using Playwright.
- 🖼️ Downloads available JPEG/PNG/WebP photos to `wwwroot/images/`.
- 📅 Creates or updates `Data/yyyy-MM-dd.json` using **Europe/Stockholm** date.
- 🔁 Runs a synchronization at startup, then every **five minutes** while the server is running.
- 🔘 Manual **Synchronize now** button.
- 🔍 Search by address/title or full listing details.
- 🗓️ Select a historical date from existing JSON snapshots.
- 🧾 Keeps already-seen records in the same day's snapshot, and records first/last seen times.
- 🔗 Original listing links; no registration or database setup required.

## 🚀 Run locally

Requires the **.NET 10 SDK**, **PowerShell** and an environment that can run Chromium.

```powershell
dotnet restore
dotnet build
pwsh bin/Debug/net10.0/playwright.ps1 install chromium
dotnet run
```

Open the localhost URL printed in your terminal.

Linux users may need to install additional browser libraries via the Playwright install script. The application does not include credentials; use on a trusted local machine unless you add authentication and rate limiting.

## 🗂️ Project layout

```text
22-walter-apartment-watch/
├── .github/workflows/build.yml     # CI build on main
├── Components/
│   ├── Pages/Home.razor             # Dashboard and archive picker
│   ├── App.razor
│   ├── Routes.razor
│   └── _Imports.razor
├── Data/                            # yyyy-MM-dd.json created at runtime
├── wwwroot/
│   ├── images/                      # Cached photographs created at runtime
│   └── app.css                      # Dark theme
├── ListingStore.cs                  # Playwright scraper, JSON storage, scheduled sync
├── Program.cs
├── appsettings.json
└── TyresoApartments.csproj
```

## ⚙️ Configuration

Edit `appsettings.json`:

```json
{
  "Scraper": {
    "SourceUrl": "https://www.bostadtyreso.se/ledigt/lagenhet",
    "ListingSelector": "a[href*='/ledigt/detalj/id/']",
    "ImageSelector": ".object-details-thumbnails-cc a[data-type='image']",
    "IntervalMinutes": 5
  }
}
```

The source site loads listings and image metadata with JavaScript. Each snapshot stores the rendered description, the original public listing fields in `sourceListing`, and the image metadata in `sourceImages`. The app downloads every published listing image, including raster floor plans, with no per-listing cap. If an image request fails, sync reports it and retains any previously saved copies. An empty result preserves the existing archive.

Set `Scraper__BrowserChannel=chrome` or `msedge` to use an installed browser instead of Playwright's bundled Chromium. If a Development session cannot access the Windows data-protection key ring, set `DataProtection__DevelopmentKeyDirectory` to a private, writable directory outside the repository.

### Example JSON format (illustrative only)

```json
{
  "date": "2026-12-02",
  "updated": "2026-12-02T08:00:00+00:00",
  "apartments": [
    {
      "id": "sha256-of-listing-url",
      "title": "Example address",
      "details": "Listing details",
      "url": "https://www.bostadtyreso.se/ledigt/detalj/id/example",
      "images": ["/images/hashed-photo.jpg"],
      "firstSeen": "2026-12-02T08:00:00+00:00",
      "lastSeen": "2026-12-02T08:00:00+00:00"
    }
  ]
}
```

JSON files and locally downloaded images are deliberately excluded from Git using `.gitignore`. To archive them, back up `Data/` and `wwwroot/images/` outside Git or configure storage separately.

## ⚠️ Verification and limitations

- A local .NET 10 build and live sync on 2026-12-02 saved three listings and nine gallery photos.
- Historical JSON files are only created on dates when the running app successfully synchronizes. Earlier history is not fabricated.
- Check the source website's terms, robots guidance, server load and photo licensing. Do not redistribute copyrighted photos without permission. Do not bypass login, captchas, or other access controls.
