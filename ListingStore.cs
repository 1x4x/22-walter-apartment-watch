using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace TyresoApartments;

public record Apartment(
    string Id,
    string Title,
    string Details,
    string Url,
    string[] Images,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen)
{
    public string? ObjectNumber { get; init; }
    public decimal? Rooms { get; init; }
    public decimal? MonthlyRent { get; init; }
    public decimal? SquareMeters { get; init; }
    public DateOnly? PublishedFrom { get; init; }
    public DateOnly? PublishedUntil { get; init; }
    public int? HighestQueuePoints { get; init; }
    public int? ApplicantCount { get; init; }
    public JsonElement? SourceListing { get; init; }
    public JsonElement? SourceImages { get; init; }

    public string? HousingType
    {
        get
        {
            if (SourceListing is { ValueKind: JsonValueKind.Object } source &&
                source.TryGetProperty("ObjectProperties", out var properties) &&
                properties.ValueKind == JsonValueKind.Array)
            {
                foreach (var property in properties.EnumerateArray())
                {
                    if (property.ValueKind != JsonValueKind.Object ||
                        !property.TryGetProperty("TextWeb", out var text) ||
                        text.ValueKind != JsonValueKind.String)
                        continue;

                    var label = text.GetString()!.Trim();
                    if (Regex.IsMatch(label, @"^ungdom(?:\b|slägenhet|sbostad)", RegexOptions.IgnoreCase))
                        return "Ungdomslägenhet";
                    if (Regex.IsMatch(label, @"^senior(?:\b|lägenhet|bostad)", RegexOptions.IgnoreCase))
                        return "Seniorlägenhet";
                }
            }

            var description = $"{Title}\n{Details}";
            if (Regex.IsMatch(description, @"\bungdoms[\s-]?(?:lägenhet|bostad)", RegexOptions.IgnoreCase))
                return "Ungdomslägenhet";
            if (Regex.IsMatch(description, @"\bsenior[\s-]?(?:lägenhet|bostad)", RegexOptions.IgnoreCase))
                return "Seniorlägenhet";
            return null;
        }
    }
}

public record Snapshot(string Date, DateTimeOffset Updated, Apartment[] Apartments);

public sealed class ListingStore(IWebHostEnvironment environment, IConfiguration settings, ILogger<ListingStore> logger)
{
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly TimeZoneInfo _stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    private string DataRoot => Path.Combine(environment.ContentRootPath, "Data");
    private string ImageRoot => Path.Combine(environment.WebRootPath, "images");
    private string Today => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _stockholm).ToString("yyyy-MM-dd");
    public DateTimeOffset ToStockholmTime(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, _stockholm);
    public string Status { get; private set; } = "Waiting for first synchronization";
    public bool IsSyncing { get; private set; }
    public DateTimeOffset? LastSuccessfulSync { get; private set; }

    public string[] Dates() => Directory.Exists(DataRoot)
        ? Directory.GetFiles(DataRoot, "????-??-??.json").Select(Path.GetFileNameWithoutExtension)
            .OfType<string>().OrderDescending().ToArray()
        : [];

    public async Task<Snapshot?> ReadAsync(string? date, CancellationToken ct = default)
    {
        if (date is null || !DateOnly.TryParseExact(date, "yyyy-MM-dd", out _))
            return null;
        var path = Path.Combine(DataRoot, date + ".json");
        if (!File.Exists(path)) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        return await JsonSerializer.DeserializeAsync<Snapshot>(stream, _json, ct);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record SourceApartment(string DetailsUrl, string? Id, decimal? NoOfRooms,
        decimal? Cost, decimal? Size, DateTime? ShowDateStart, DateTime? ShowDateEnd,
        int? HighestApplicantScore, int? NumberOfApplicants)
    {
        [JsonIgnore]
        public JsonElement Raw { get; init; }
    }

    private static async Task<JsonElement> ReadSourceDataAsync(IResponse response)
    {
        if (!response.Ok)
            throw new InvalidOperationException($"Source data returned HTTP {response.Status}.");
        using var envelope = JsonDocument.Parse(await response.TextAsync());
        if (envelope.RootElement.GetProperty("status").GetString() != "success")
            throw new InvalidOperationException("The source reported an error loading listing data.");
        var data = envelope.RootElement.GetProperty("data");
        if (data.ValueKind != JsonValueKind.String)
            return data.Clone();
        using var parsed = JsonDocument.Parse(data.GetString()!);
        return parsed.RootElement.Clone();
    }

    private static string[] GetPublicImageUrls(Uri origin, JsonElement images) =>
        images.ValueKind != JsonValueKind.Array ? [] : images.EnumerateArray()
            .Where(item => !item.TryGetProperty("DisplayLimitedToState", out var limited) ||
                limited.ValueKind != JsonValueKind.True)
            .Select(item =>
            {
                var external = item.GetProperty("ExternalUrl").GetString();
                if (!string.IsNullOrWhiteSpace(external))
                    return new Uri(origin, external).AbsoluteUri;
                var guid = item.GetProperty("Guid").GetGuid();
                var extension = item.GetProperty("Extension").GetString();
                var changed = item.GetProperty("DateChanged").GetString();
                return new Uri(origin, $"/Content/ImageUrl?guid={guid}&width=0&height=0&crop=True&extension={extension}&datechanged={changed}").AbsoluteUri;
            }).Distinct().ToArray();

    private static DateOnly? DatePart(DateTime? date) =>
        date is { } value ? DateOnly.FromDateTime(value) : null;

    private static bool IsValidListing(string value, Uri origin)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var url)
            && url.Scheme == Uri.UriSchemeHttps
            && url.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase)
            && url.AbsolutePath.Contains("/ledigt/detalj/id/", StringComparison.OrdinalIgnoreCase);
    }

    public async Task SyncAsync(CancellationToken ct = default)
    {
        if (!await _syncGate.WaitAsync(0, ct)) return;
        IsSyncing = true;
        Status = "Synchronizing apartments…";
        try
        {
            Directory.CreateDirectory(DataRoot);
            Directory.CreateDirectory(ImageRoot);

            var source = settings["Scraper:SourceUrl"] ?? "https://www.bostadtyreso.se/ledigt/lagenhet";
            var origin = new Uri(source);
            var selector = settings["Scraper:ListingSelector"] ?? "a[href*='/ledigt/detalj/id/']";
            var imageSelector = settings["Scraper:ImageSelector"]
                ?? ".object-details-thumbnails-cc a[data-type='image']";
            var isTyreso = origin.Host.Equals("www.bostadtyreso.se", StringComparison.OrdinalIgnoreCase);

            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Channel = settings["Scraper:BrowserChannel"]
            });
            var page = await browser.NewPageAsync();
            var navigation = new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 45000 };
            IResponse? listResponse = null;
            var sourceDetails = new Dictionary<string, SourceApartment>(StringComparer.OrdinalIgnoreCase);
            if (isTyreso)
            {
                var response = await page.RunAndWaitForResponseAsync(
                    async () => { listResponse = await page.GotoAsync(source, navigation); },
                    candidate => Uri.TryCreate(candidate.Url, UriKind.Absolute, out var address) &&
                        address.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase) &&
                        address.AbsolutePath.Equals("/rentalobject/Listapartment/published", StringComparison.OrdinalIgnoreCase),
                    new() { Timeout = 45000 });
                var data = await ReadSourceDataAsync(response);
                foreach (var row in data.EnumerateArray())
                {
                    var item = row.Deserialize<SourceApartment>(_json)!;
                    if (Uri.TryCreate(origin, item.DetailsUrl, out var address) && IsValidListing(address.AbsoluteUri, origin))
                        sourceDetails[address.AbsolutePath] = item with { Raw = row };
                }
            }
            else
            {
                listResponse = await page.GotoAsync(source, navigation);
            }
            if (listResponse is not { Ok: true })
                throw new InvalidOperationException($"Listing page returned HTTP {listResponse?.Status}.");

            var listings = page.Locator(selector);
            var emptyResult = page.GetByText("Inga träffar hittades.", new() { Exact = true });
            await listings.First.Or(emptyResult).First.WaitForAsync(new() { Timeout = 20000 });
            var loadMore = page.Locator("button[data-cy='list-load-more']");
            while (await loadMore.IsVisibleAsync())
            {
                ct.ThrowIfCancellationRequested();
                var previousCount = await listings.CountAsync();
                await loadMore.ClickAsync(new() { Timeout = 10000 });
                await listings.Nth(previousCount).WaitForAsync(new() { Timeout = 10000 });
            }

            var urls = await listings.EvaluateAllAsync<string[]>(
                "els => [...new Set(els.map(e => e.href).filter(Boolean))]");
            var uniqueUrls = urls.Where(url => IsValidListing(url, origin)).Distinct().ToArray();
            if (uniqueUrls.Length == 0)
            {
                if (!await emptyResult.IsVisibleAsync())
                    throw new InvalidOperationException("No listing links found. Verify Scraper:ListingSelector.");
                Status = "The source reports no available apartments.";
                LastSuccessfulSync = DateTimeOffset.UtcNow;
                return;
            }

            var date = Today;
            var old = await ReadAsync(date, ct);
            var previous = (old?.Apartments ?? []).ToDictionary(x => x.Id);
            var fetched = new List<Apartment>();
            var imageFailures = 0;
            foreach (var url in uniqueUrls)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    IResponse? detail = null;
                    JsonElement? sourceImages = null;
                    if (isTyreso)
                    {
                        try
                        {
                            var album = await page.RunAndWaitForResponseAsync(
                                async () => { detail = await page.GotoAsync(url, navigation); },
                                response => Uri.TryCreate(response.Url, UriKind.Absolute, out var address) &&
                                    address.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase) &&
                                    address.AbsolutePath.Equals("/api/v1/rentalobject/image", StringComparison.OrdinalIgnoreCase),
                                new() { Timeout = 15000 });
                            sourceImages = await ReadSourceDataAsync(album);
                        }
                        catch (Exception ex) when (ex is PlaywrightException or TimeoutException
                            or JsonException or InvalidOperationException)
                        {
                            imageFailures++;
                            logger.LogWarning(ex, "Unable to verify the complete image list for {Url}", url);
                        }
                    }
                    else
                    {
                        detail = await page.GotoAsync(url, navigation);
                    }
                    if (detail is not { Ok: true } || !IsValidListing(page.Url, origin))
                    {
                        logger.LogWarning("Listing unavailable: {Url} (HTTP {Status})", url, detail?.Status);
                        continue;
                    }

                    var title = (await page.Locator("#pageViewModelTitle").InnerTextAsync(new() { Timeout = 15000 })).Trim();
                    var details = (await page.Locator("#zeBody .card:has(> .object-details-image-container-cc)")
                        .InnerTextAsync(new() { Timeout = 15000 })).Trim();
                    var imageUrls = sourceImages is { } albumData ? GetPublicImageUrls(origin, albumData) : [];
                    if (sourceImages is null)
                    {
                        var gallery = page.Locator(imageSelector);
                        try
                        {
                            await gallery.First.WaitForAsync(new() { State = WaitForSelectorState.Attached, Timeout = 5000 });
                            imageUrls = await gallery.EvaluateAllAsync<string[]>(
                                "els => [...new Set(els.map(e => e.href || e.currentSrc || e.src).filter(Boolean))]");
                        }
                        catch (TimeoutException)
                        {
                            logger.LogInformation("No gallery images appeared for {Url}", url);
                        }
                    }
                    var images = new List<string>();

                    foreach (var imageUrl in imageUrls)
                    {
                        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var imageUri)
                            || imageUri.Scheme != Uri.UriSchemeHttps)
                        {
                            imageFailures++;
                            continue;
                        }
                        try
                        {
                            var response = await page.APIRequest.GetAsync(imageUrl,
                                new APIRequestContextOptions { Timeout = 15000 });
                            await using var responseLease = response;
                            if (!response.Ok)
                                throw new InvalidOperationException($"Image returned HTTP {response.Status}.");
                            var mime = response.Headers.GetValueOrDefault("content-type", "").Split(';')[0];
                            var extension = mime switch
                            {
                                "image/jpeg" => ".jpg",
                                "image/png" => ".png",
                                "image/webp" => ".webp",
                                "image/gif" => ".gif",
                                "image/avif" => ".avif",
                                "image/bmp" => ".bmp",
                                _ => null
                            };
                            if (extension is null)
                                throw new InvalidOperationException($"Unsupported image type: {mime}.");
                            var bytes = await response.BodyAsync();
                            if (bytes.Length == 0)
                                throw new InvalidOperationException("Image response was empty.");
                            var name = Hash(imageUrl) + extension;
                            var imagePath = Path.Combine(ImageRoot, name);
                            if (!File.Exists(imagePath))
                            {
                                var temporaryImage = imagePath + ".tmp";
                                await File.WriteAllBytesAsync(temporaryImage, bytes, ct);
                                File.Move(temporaryImage, imagePath, overwrite: true);
                            }
                            images.Add("/images/" + name);
                        }
                        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or InvalidOperationException or IOException)
                        {
                            imageFailures++;
                            logger.LogWarning(ex, "Image download failed: {ImageUrl}", imageUrl);
                        }
                    }

                    var id = Hash(url);
                    var now = DateTimeOffset.UtcNow;
                    previous.TryGetValue(id, out var prior);
                    sourceDetails.TryGetValue(new Uri(url).AbsolutePath, out var sourceDetail);
                    fetched.Add(new Apartment(id, title, details, url,
                        images.Concat(prior?.Images ?? []).Distinct().ToArray(),
                        prior?.FirstSeen ?? now, now)
                    {
                        ObjectNumber = sourceDetail?.Id,
                        Rooms = sourceDetail?.NoOfRooms,
                        MonthlyRent = sourceDetail?.Cost,
                        SquareMeters = sourceDetail?.Size,
                        PublishedFrom = DatePart(sourceDetail?.ShowDateStart),
                        PublishedUntil = DatePart(sourceDetail?.ShowDateEnd),
                        HighestQueuePoints = sourceDetail?.HighestApplicantScore,
                        ApplicantCount = sourceDetail?.NumberOfApplicants,
                        SourceListing = sourceDetail?.Raw ?? prior?.SourceListing,
                        SourceImages = sourceImages ?? prior?.SourceImages
                    });
                }
                catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                {
                    logger.LogWarning(ex, "Failed to fetch apartment {Url}", url);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
            }

            if (fetched.Count == 0)
                throw new InvalidOperationException("No apartments could be verified; existing JSON was preserved.");

            var merged = previous.Values.Concat(fetched).GroupBy(x => x.Id)
                .Select(group => group.Last()).OrderBy(x => x.Title).ToArray();
            var snapshot = new Snapshot(date, DateTimeOffset.UtcNow, merged);
            var path = Path.Combine(DataRoot, date + ".json");
            var temporary = path + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(snapshot, _json), ct);
            File.Move(temporary, path, overwrite: true);
            LastSuccessfulSync = snapshot.Updated;
            Status = $"Saved {fetched.Count} verified listings on {date}.";
            if (imageFailures > 0)
                Status += $" Image requests failed: {imageFailures}. Previously saved images were kept.";
            logger.LogInformation("{Status}", Status);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Status = "Synchronization cancelled.";
        }
        catch (Exception ex)
        {
            Status = ex.GetBaseException() is Win32Exception { NativeErrorCode: 1260 }
                ? ""
                : "Synchronization failed.";
            logger.LogError(ex, "Apartment synchronization failed");
        }
        finally
        {
            IsSyncing = false;
            _syncGate.Release();
        }
    }
}

public sealed class SyncWorker(ListingStore store, IConfiguration settings, ILogger<SyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(5, settings.GetValue("Scraper:IntervalMinutes", 5)));
        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                await store.SyncAsync(ct);
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        logger.LogInformation("Apartment synchronization worker stopped");
    }
}
