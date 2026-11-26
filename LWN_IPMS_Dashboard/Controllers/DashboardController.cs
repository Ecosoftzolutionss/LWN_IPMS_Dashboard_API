using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using static LWN_IPMS_Dashboard.Dtos;
using static LWN_IPMS_Dashboard.Entities;

namespace LWN_IPMS_Dashboard.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class DashboardController : ControllerBase
    {
        private const string DefaultColour = "#0000FF";
        private const int DefaultSeconds = 8;
        private const int DefaultRows = 11;

        // =========================================================
        // STOCK RULE (used by BOTH boards, so they always agree)
        // ---------------------------------------------------------
        //   Stock in hand  = posted GRN quantity - ALL material issues
        //                    (same figure the GRN / DFN_BMS screens show)
        //
        //   Pallet list    = pallet balance (pallet qty - qty issued from
        //                    THAT pallet), fully issued pallets hidden,
        //                    FIFO order = pallet number.
        //
        //   OLD BUG: Stock was the SUM OF THE PALLET BALANCES. If part of
        //   a GRN has no GRN_PALLET rows (e.g. item 53: GRN 41,100 but
        //   pallets only 36,600) that quantity was silently lost, so the
        //   board showed 3,100 instead of 41,100 - 33,500 = 7,600.
        //
        //   Set UseLedgerStock = false to go back to "sum of pallets".
        // =========================================================
        private const bool UseLedgerStock = true;

        private readonly AppDbContext _db;
        private readonly ILogger<DashboardController> _logger;

        public DashboardController(AppDbContext db, ILogger<DashboardController> logger)
        {
            _db = db;
            _logger = logger;
        }

        private sealed record PalletBal(
      int ItemId, int Id, string PalletNo, decimal Quantity, string FifoNo);

        private static string GetLevel(decimal stock, ItemMaster i) =>
            stock <= i.DangerLevel ? "Danger" :
            stock <= i.ReorderLevel ? "Re-order" : "Safety";

        private static string FifoCode(string? palletNo)
        {
            if (string.IsNullOrEmpty(palletNo)) return "";
            var idx = palletNo.IndexOf('-');
            return idx > 0 ? palletNo[..idx] : palletNo;
        }

        private static int Num(string? palletNo)
        {
            var m = Regex.Match(palletNo ?? "", @"(\d+)$");
            return m.Success && int.TryParse(m.Value, out var n) ? n : 0;
        }

        private static decimal StockOf(decimal received, decimal issued, decimal palletStock) =>
            UseLedgerStock ? Math.Max(received - issued, 0m) : palletStock;

        private async Task<Dictionary<string, string>> LoadColoursAsync()
        {
            var list = await _db.PalletTypes.AsNoTracking().ToListAsync();
            return list
                .Where(x => !string.IsNullOrWhiteSpace(x.ColourCode) &&
                            !string.IsNullOrWhiteSpace(x.PalletName))
                .GroupBy(x => x.PalletName.Trim().ToUpperInvariant())
                .ToDictionary(g => g.Key, g => g.First().ColourCode!.Trim());
        }

        private static string ColourFor(Dictionary<string, string> map, string? palletNo)
        {
            var code = FifoCode(palletNo).Trim().ToUpperInvariant();
            return map.TryGetValue(code, out var c) ? c : DefaultColour;
        }

        private Task<List<int>> LoadConfiguredItemIdsAsync() =>
            _db.DashboardPartConfigs.AsNoTracking()
               .OrderBy(x => x.Position).ThenBy(x => x.Id)
               .Select(x => x.ItemId)
               .ToListAsync();

        /// <summary>
        /// One place that works out received, issued and pallet balances,
        /// so the FIFO board and the Part board can never disagree.
        /// </summary>
        private async Task<(Dictionary<int, decimal> Received,
                            Dictionary<int, decimal> Issued,
                            List<PalletBal> Pallets)> LoadStockAsync(List<int> itemIds)
        {
            var received = await _db.GrnLines.AsNoTracking()
                .Where(l => l.IsPosted && itemIds.Contains(l.ItemId))
                .GroupBy(l => l.ItemId)
                .Select(g => new { ItemId = g.Key, Qty = g.Sum(l => l.Quantity) })
                .ToDictionaryAsync(x => x.ItemId, x => x.Qty);

            var issued = await _db.MaterialIssues.AsNoTracking()
                .Where(i => itemIds.Contains(i.ItemId))
                .GroupBy(i => i.ItemId)
                .Select(g => new { ItemId = g.Key, Qty = g.Sum(i => i.Quantity) })
                .ToDictionaryAsync(x => x.ItemId, x => x.Qty);

            var palletRows = await (from p in _db.GrnPallets.AsNoTracking()
                                    join l in _db.GrnLines.AsNoTracking() on p.GrnLineId equals l.Id
                                    where l.IsPosted && itemIds.Contains(l.ItemId)
                                    select new
                                    {
                                        l.ItemId,
                                        p.Id,
                                        p.PalletNo,
                                        OriginalQty = p.Quantity,
                                        l.FifoPalletNo,
                                        IssuedQty = _db.MaterialIssues
                                            .Where(m => m.GrnPalletId == p.Id)
                                            .Sum(m => (decimal?)m.Quantity) ?? 0m
                                    })
                         .ToListAsync();

            // FIFO = oldest FIFO number first (F26100126 < F26100206 < F26110015),
            // pallets without a FIFO number go last, then pallet id.
            // (NOT the pallet number: N4IN-01.. is reused by newer GRNs.)
            var pallets = palletRows
                .Select(x => new PalletBal(x.ItemId, x.Id, x.PalletNo,
                                           x.OriginalQty - x.IssuedQty,
                                           x.FifoPalletNo ?? ""))
                .Where(x => x.Quantity > 0)
                .OrderBy(x => string.IsNullOrEmpty(x.FifoNo))
                .ThenBy(x => x.FifoNo.Length)
                .ThenBy(x => x.FifoNo, StringComparer.Ordinal)
                .ThenBy(x => x.Id)
                .ToList();

            return (received, issued, pallets);
        }

        [HttpGet("config")]
        public async Task<ActionResult<DashboardConfigDto>> Config()
        {
            try
            {
                var s = await _db.DashboardSettings.AsNoTracking()
                                 .OrderBy(x => x.Id).FirstOrDefaultAsync();
                var ids = await LoadConfiguredItemIdsAsync();

                var seconds = s != null && s.DisplaySeconds > 0 ? s.DisplaySeconds : DefaultSeconds;
                var rows = s != null && s.DisplayRows > 0 ? s.DisplayRows : DefaultRows;

                return Ok(new DashboardConfigDto(rows, seconds, ids));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in Config");
                return StatusCode(500, new { message = "Unexpected error while loading dashboard configuration.", detail = ex.Message });
            }
        }

        [HttpGet("documents")]
        public async Task<IActionResult> Documents()
        {
            try
            {
                var s = await _db.DashboardSettings.AsNoTracking()
                                 .OrderBy(x => x.Id).FirstOrDefaultAsync();

                var files = new List<object>();
                var folder = s?.InputPath?.Trim();

                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                {
                    files = new DirectoryInfo(folder)
                        .EnumerateFiles("*.pdf", SearchOption.TopDirectoryOnly)
                        .Where(f => f.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                                 && (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                        .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(f => (object)new
                        {
                            name = f.Name,
                            version = f.LastWriteTimeUtc.Ticks
                        })
                        .ToList();
                }

                return Ok(new { files });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in Documents");
                return StatusCode(500, new { message = "Unexpected error while loading documents.", detail = ex.Message });
            }
        }

        // Streams one PDF from the Input Path (file name only, no sub-folders).
        [HttpGet("document/{name}")]
        public async Task<IActionResult> Document(string name)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(name) ||
                    name != Path.GetFileName(name) ||
                    !name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest(new { message = "Invalid document name." });
                }

                var s = await _db.DashboardSettings.AsNoTracking()
                                 .OrderBy(x => x.Id).FirstOrDefaultAsync();

                var folder = s?.InputPath?.Trim();
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                    return NotFound(new { message = "Input path is not configured or does not exist." });

                var root = Path.GetFullPath(folder)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(Path.Combine(root, name));

                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    !System.IO.File.Exists(full))
                {
                    return NotFound(new { message = "Document not found." });
                }

                return PhysicalFile(full, "application/pdf", enableRangeProcessing: true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in Document {Name}", name);
                return StatusCode(500, new { message = "Unexpected error while loading the document." });
            }
        }

        // ---------- Dashboard 1 : FIFO board ----------
        [HttpGet("fifo-board")]
        public async Task<ActionResult<List<FifoBoardRow>>> FifoBoard()
        {
            try
            {
                var colours = await LoadColoursAsync();
                var configured = await LoadConfiguredItemIdsAsync();

                var allItems = await _db.Items.AsNoTracking().ToListAsync();

                var items = configured.Count > 0
                    ? configured
                        .Select(id => allItems.FirstOrDefault(i => i.Id == id))
                        .Where(i => i != null)
                        .Select(i => i!)
                        .ToList()
                    : allItems;

                var itemIds = items.Select(i => i.Id).ToList();

                var (received, issuedTotals, pallets) = await LoadStockAsync(itemIds);

                var allIssues = await _db.MaterialIssues.AsNoTracking()
                                         .Where(i => itemIds.Contains(i.ItemId))
                                         .ToListAsync();

                var result = new List<FifoBoardRow>();
                int sl = 1;

                foreach (var item in items)
                {
                    var ip = pallets.Where(x => x.ItemId == item.Id).ToList();
                    var itemIssues = allIssues.Where(i => i.ItemId == item.Id).ToList();

                    if (configured.Count == 0 && ip.Count == 0 && itemIssues.Count == 0) continue;

                    var rec = received.TryGetValue(item.Id, out var r) ? r : 0m;
                    var iss = issuedTotals.TryGetValue(item.Id, out var d) ? d : 0m;
                    var stock = StockOf(rec, iss, ip.Sum(x => x.Quantity));

                    var girn = itemIssues
                        .OrderByDescending(i => i.IssueDate)
                        .ThenByDescending(i => i.Id)
                        .FirstOrDefault()?.GrnNumber;

                    var gi = string.IsNullOrEmpty(girn)
                        ? itemIssues.Where(_ => false).ToList()
                        : itemIssues.Where(i => i.GrnNumber == girn).ToList();

                    string? range = null;
                    if (gi.Count > 0)
                    {
                        var nums = gi.Select(i => Num(i.PalletNo)).Where(n => n > 0).ToList();
                        if (nums.Count > 0)
                            range = nums.Min() == nums.Max()
                                ? $"{nums.Min()}"
                                : $"{nums.Min()}~{nums.Max()}";
                    }

                    var sequence = ip.Count > 0
                        ? $"From Pallet No. {Num(ip.First().PalletNo)} ~ {Num(ip.Last().PalletNo)}"
                        : "-";

                    result.Add(new FifoBoardRow(
                        item.Id,
                        sl++,
                        item.ItemNumber,
                        item.ItemName,
                        ip.Count > 0 ? FifoCode(ip[0].PalletNo) : "",
                        ip.Count > 0 ? ColourFor(colours, ip[0].PalletNo) : "",
                        girn,
                        range,
                        gi.Sum(i => i.Quantity),
                        sequence,
                        stock,
                        GetLevel(stock, item)));
                }

                return Ok(result);
            }
            catch (DbUpdateException ex)
            {
                _logger.LogError(ex, "Database error in FifoBoard");
                return StatusCode(500, new { message = "Database error while loading FIFO board.", detail = ex.InnerException?.Message ?? ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Data mapping error in FifoBoard");
                return StatusCode(500, new { message = "Data mapping error while loading FIFO board.", detail = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in FifoBoard");
                return StatusCode(500, new { message = "Unexpected error while loading FIFO board.", detail = ex.Message });
            }
        }

        // ---------- Diagnostic : why pallet stock <> GRN stock ----------
        // GET api/dashboard/stock-check                 (only parts that differ)
        // GET api/dashboard/stock-check?onlyMismatch=false
        [HttpGet("stock-check")]
        public async Task<IActionResult> StockCheck([FromQuery] bool onlyMismatch = true)
        {
            try
            {
                var configured = await LoadConfiguredItemIdsAsync();

                var itemsQuery = _db.Items.AsNoTracking().AsQueryable();
                if (configured.Count > 0)
                    itemsQuery = itemsQuery.Where(i => configured.Contains(i.Id));

                var items = await itemsQuery.ToListAsync();
                var itemIds = items.Select(i => i.Id).ToList();

                var receivedByItem = await _db.GrnLines.AsNoTracking()
                    .Where(l => l.IsPosted && itemIds.Contains(l.ItemId))
                    .GroupBy(l => l.ItemId)
                    .Select(g => new { ItemId = g.Key, Qty = g.Sum(l => l.Quantity) })
                    .ToDictionaryAsync(x => x.ItemId, x => x.Qty);

                var issuedByItem = await _db.MaterialIssues.AsNoTracking()
                    .Where(i => itemIds.Contains(i.ItemId))
                    .GroupBy(i => i.ItemId)
                    .Select(g => new { ItemId = g.Key, Qty = g.Sum(i => i.Quantity) })
                    .ToDictionaryAsync(x => x.ItemId, x => x.Qty);

                var palletRows = await (from p in _db.GrnPallets.AsNoTracking()
                                        join l in _db.GrnLines.AsNoTracking() on p.GrnLineId equals l.Id
                                        where l.IsPosted && itemIds.Contains(l.ItemId)
                                        select new
                                        {
                                            l.ItemId,
                                            OriginalQty = p.Quantity,
                                            IssuedQty = _db.MaterialIssues
                                                .Where(m => m.GrnPalletId == p.Id)
                                                .Sum(m => (decimal?)m.Quantity) ?? 0m
                                        })
                                       .ToListAsync();

                var rows = items.Select(item =>
                {
                    var received = receivedByItem.TryGetValue(item.Id, out var rc) ? rc : 0m;
                    var issued = issuedByItem.TryGetValue(item.Id, out var isd) ? isd : 0m;

                    var mine = palletRows.Where(x => x.ItemId == item.Id).ToList();

                    var palletQty = mine.Sum(x => x.OriginalQty);
                    var issuedOnPallets = mine.Sum(x => x.IssuedQty);
                    var palletStock = mine
                        .Select(x => x.OriginalQty - x.IssuedQty)
                        .Where(b => b > 0)
                        .Sum();
                    var overIssued = mine
                        .Where(x => x.IssuedQty > x.OriginalQty)
                        .Sum(x => x.IssuedQty - x.OriginalQty);

                    var ledgerStock = received - issued;

                    var reasons = new List<string>();
                    if (received - palletQty != 0)
                        reasons.Add("Posted GRN qty does not match pallet qty (some received qty has no pallet)");
                    if (issued - issuedOnPallets != 0)
                        reasons.Add("Material issue not linked to a pallet");
                    if (overIssued > 0)
                        reasons.Add("A pallet was issued more than its quantity");
                    if (ledgerStock < 0)
                        reasons.Add("Issued more than received");

                    return new
                    {
                        itemId = item.Id,
                        partNo = item.ItemNumber,
                        partName = item.ItemName,

                        received,
                        issued,
                        ledgerStock,

                        palletQty,
                        issuedOnPallets,
                        palletStock,

                        receivedNotInPallets = received - palletQty,
                        issuedWithoutPallet = issued - issuedOnPallets,
                        overIssuedPalletQty = overIssued,

                        gap = ledgerStock - palletStock,
                        reasons
                    };
                })
                .Where(r => !onlyMismatch || r.gap != 0 || r.reasons.Count > 0)
                .OrderByDescending(r => Math.Abs(r.gap))
                .ToList();

                return Ok(new
                {
                    partsChecked = items.Count,
                    mismatchCount = rows.Count(r => r.gap != 0 || r.reasons.Count > 0),
                    rows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in StockCheck");
                return StatusCode(500, new { message = "Unexpected error while checking stock.", detail = ex.Message });
            }
        }

        // ---------- Diagnostic : pallet by pallet, issue by issue ----------
        // GET api/dashboard/pallet-check/{itemId}
        [HttpGet("pallet-check/{itemId:int}")]
        public async Task<IActionResult> PalletCheck(int itemId)
        {
            try
            {
                var item = await _db.Items.AsNoTracking()
                                          .FirstOrDefaultAsync(i => i.Id == itemId);
                if (item == null)
                    return NotFound(new { message = $"Item {itemId} not found." });

                var lines = await _db.GrnLines.AsNoTracking()
                                     .Where(l => l.ItemId == itemId)
                                     .ToListAsync();
                var lineIds = lines.Select(l => l.Id).ToList();

                var palletList = await _db.GrnPallets.AsNoTracking()
                                          .Where(p => lineIds.Contains(p.GrnLineId))
                                          .ToListAsync();

                var issues = await _db.MaterialIssues.AsNoTracking()
                                      .Where(i => i.ItemId == itemId)
                                      .OrderBy(i => i.IssueDate).ThenBy(i => i.Id)
                                      .ToListAsync();

                var palletById = palletList.ToDictionary(p => p.Id);
                var lineById = lines.ToDictionary(l => l.Id);

                var issuedByPallet = issues
                    .Where(i => i.GrnPalletId != null)
                    .GroupBy(i => i.GrnPalletId!.Value)
                    .ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));

                var palletRows = palletList
                    .OrderBy(p => Num(p.PalletNo)).ThenBy(p => p.Id)
                    .Select(p =>
                    {
                        var issued = issuedByPallet.TryGetValue(p.Id, out var q) ? q : 0m;
                        var posted = lineById.TryGetValue(p.GrnLineId, out var ln) && ln.IsPosted;

                        return new
                        {
                            palletId = p.Id,
                            palletNo = p.PalletNo,
                            grnLineId = p.GrnLineId,
                            posted,
                            createdDate = p.CreatedDate,
                            originalQty = p.Quantity,
                            issuedQty = issued,
                            remaining = p.Quantity - issued
                        };
                    })
                    .Where(p => p.posted)
                    .ToList();

                var lineRows = lines
                    .Where(l => l.IsPosted)
                    .Select(l =>
                    {
                        var pq = palletList.Where(p => p.GrnLineId == l.Id).Sum(p => p.Quantity);
                        return new
                        {
                            grnLineId = l.Id,
                            grnHeaderId = l.GrnHeaderId,
                            lineQty = l.Quantity,
                            palletQty = pq,
                            gap = l.Quantity - pq
                        };
                    })
                    .Where(x => x.gap != 0)
                    .OrderByDescending(x => Math.Abs(x.gap))
                    .ToList();

                var issueRows = issues.Select(i =>
                {
                    GrnPallet? linked = null;
                    if (i.GrnPalletId != null)
                        palletById.TryGetValue(i.GrnPalletId.Value, out linked);

                    var problems = new List<string>();

                    if (i.GrnPalletId == null)
                        problems.Add("Not linked to any pallet");
                    else if (linked == null)
                        problems.Add("Linked pallet does not exist");
                    else if (!string.IsNullOrWhiteSpace(i.PalletNo) &&
                             Num(i.PalletNo) != Num(linked.PalletNo))
                        problems.Add($"Issue says pallet {i.PalletNo} but the quantity was deducted from pallet {linked.PalletNo}");

                    if (linked != null && i.Quantity > linked.Quantity)
                        problems.Add("Issue quantity is bigger than the pallet quantity");

                    return new
                    {
                        issueId = i.Id,
                        issueNumber = i.IssueNumber,
                        grnNumber = i.GrnNumber,
                        issueDate = i.IssueDate,
                        qty = i.Quantity,
                        palletNoOnIssue = i.PalletNo,
                        deductedFromPalletNo = linked?.PalletNo,
                        problems
                    };
                }).ToList();

                var received = lines.Where(l => l.IsPosted).Sum(l => l.Quantity);
                var totalIssued = issues.Sum(i => i.Quantity);
                var issuedOnPallets = issuedByPallet.Values.Sum();
                var stockOnPallets = palletRows.Where(p => p.remaining > 0).Sum(p => p.remaining);

                return Ok(new
                {
                    part = new { item.Id, item.ItemNumber, item.ItemName },

                    summary = new
                    {
                        received,
                        totalIssued,
                        ledgerStock = received - totalIssued,
                        palletQty = palletRows.Sum(p => p.originalQty),
                        issuedOnPallets,
                        issuedNotOnPallets = totalIssued - issuedOnPallets,
                        stockOnPallets,
                        gap = (received - totalIssued) - stockOnPallets
                    },

                    nextFifoPallet = palletRows
                        .Where(p => p.remaining > 0)
                        .Select(p => p.palletNo)
                        .FirstOrDefault(),

                    grnLinesWherePalletsDoNotAddUp = lineRows,
                    issuesWithProblems = issueRows.Where(r => r.problems.Count > 0).ToList(),
                    pallets = palletRows,
                    issues = issueRows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in PalletCheck for item {ItemId}", itemId);
                return StatusCode(500, new { message = "Unexpected error while checking pallets.", detail = ex.Message });
            }
        }

        // ---------- Dashboard 2 : Part board ----------
        [HttpGet("part/{itemId:int}")]
        public async Task<ActionResult<PartBoardDto>> PartBoard(int itemId)
        {
            try
            {
                var item = await _db.Items.AsNoTracking()
                                          .FirstOrDefaultAsync(i => i.Id == itemId);
                if (item == null)
                    return NotFound(new { message = $"Item {itemId} not found." });

                var colours = await LoadColoursAsync();

                var (received, issuedTotals, allPallets) = await LoadStockAsync(new List<int> { itemId });
                var pallets = allPallets.Where(p => p.ItemId == itemId).ToList();

                string area = "-";
                if (pallets.Count > 0)
                {
                    // Look at ALL available pallets (not only the first one) and use the
                    // first pallet in FIFO order that has a rack location.
                    var palletIds = pallets.Select(p => p.Id).ToList();

                    var locations = await (from sm in _db.StoreMovements.AsNoTracking()
                                           join rr in _db.RackRows.AsNoTracking() on sm.RackRowId equals rr.Id
                                           join rc in _db.RackColumns.AsNoTracking() on rr.RackColumnId equals rc.Id
                                           join lr in _db.LocationRacks.AsNoTracking() on rc.LocationRackId equals lr.Id
                                           where sm.GrnPalletId != null && palletIds.Contains(sm.GrnPalletId.Value)
                                           select new { PalletId = sm.GrnPalletId.Value, MovementId = sm.Id, lr.RackNo })
                                          .ToListAsync();

                    // latest movement per pallet = where the pallet is now
                    var rackByPallet = locations
                        .GroupBy(x => x.PalletId)
                        .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.MovementId).First().RackNo);

                    foreach (var p in pallets)
                    {
                        if (rackByPallet.TryGetValue(p.Id, out var rack) && !string.IsNullOrWhiteSpace(rack))
                        {
                            area = $"Rack {rack.Trim()}";
                            break;
                        }
                    }
                }

                var rec = received.TryGetValue(itemId, out var r) ? r : 0m;
                var iss = issuedTotals.TryGetValue(itemId, out var d) ? d : 0m;
                var stock = StockOf(rec, iss, pallets.Sum(x => x.Quantity));

                var dto = new PartBoardDto(
                    item.ItemModel ?? "",
                    item.ItemNumber,
                    item.ItemName,
                    pallets.Select(x => new PalletDto(x.PalletNo, x.Quantity, ColourFor(colours, x.PalletNo))).ToList(),
                    area,
                    pallets.FirstOrDefault()?.PalletNo,
                    stock,
                    GetLevel(stock, item));

                return Ok(dto);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Data mapping error in PartBoard for item {ItemId}", itemId);
                return StatusCode(500, new { message = "Data mapping error while loading part board.", detail = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in PartBoard for item {ItemId}", itemId);
                return StatusCode(500, new { message = "Unexpected error while loading part board.", detail = ex.Message });
            }
        }
    }
}