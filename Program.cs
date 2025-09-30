// Program.cs — AplikacjaFinansowa.Cli
// .NET 8, top-level statements

using System.Globalization;
using Finance.Core;
using Finance.Infrastructure;

// ===================== Pomocnicze =====================

static string? ArgAfter(string[] args, string token)
{
    var i = Array.IndexOf(args, token);
    return (i >= 0 && i + 1 < args.Length) ? args[i + 1] : null;
}

static DateOnly ParseMonthArg(string[] args, DateOnly fallback)
{
    var raw = ArgAfter(args, "--month"); // format: yyyy-MM
    if (raw is not null &&
        DateOnly.TryParseExact(raw + "-01", "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var m))
    {
        return m;
    }
    return fallback;
}

static void ExportCsv(IEnumerable<TimelineEvent> events, string path)
{
    using var w = new StreamWriter(path);
    w.WriteLine("Date,Kind,Net,Vat,Gross,Meta");
    foreach (var e in events)
        w.WriteLine($"{e.Date:yyyy-MM-dd},{e.Kind},{e.Net:F2},{e.Vat:F2},{e.Gross:F2},\"{e.Meta.Replace("\"", "\"\"")}\"");
}

static void PrintHelp()
{
    Console.WriteLine("""
    Użycie:
      dotnet run -- [komenda] [opcje]

    Komendy:
      income:add "Nazwa" stawka_h godz_dzien dni_mies
         - dodaje źródło B2B (stawki licz/rozdzielaj kropką, np. 150.5)
      expense:add "Nazwa" kwota_netto stawkaVAT odliczenieVAT% dzien
         - dodaje stały koszt (np. 1800 0.23 50 20)
      list
         - wypisuje źródła i koszty
      build [--month yyyy-MM] [--csv "C:\ścieżka\plik.csv"]
         - przelicza miesiąc, zapisuje zdarzenia do DB; opcjonalnie eksport CSV

    Przykłady:
      dotnet run -- income:add "Kontrakt A" 150 6 20
      dotnet run -- expense:add "Auto (leasing)" 1800 0.23 50 20
      dotnet run -- list
      dotnet run -- build --month 2025-10 --csv "C:\temp\events.csv"
    """);
}

// ===================== Start DB =====================

using var db = FinanceDb.Create();                // SQLite w %LOCALAPPDATA%\FinApp\fin.db
await db.Database.EnsureCreatedAsync();           // na później możesz przejść na migracje

// ===================== Settings (twórz, jeśli brak) =====================

var settings = db.Settings.FirstOrDefault();
if (settings is null)
{
    settings = new AppSettings
    {
        IsVatPayer = true,
        RyczaltRate = 0.12m,
        VatDueDay = 25,
        TaxDueDay = 20,
        ZusDueDay = 20,
        PpeDueDay = 20,
        ZusMonthly = 0m // nieużywane, bo ZUS liczymy per-źródło; zostaw 0
    };
    db.Settings.Add(settings);
    await db.SaveChangesAsync();
}

// ===================== Komendy CLI =====================

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
{
    PrintHelp();
    return;
}

// income:add "Nazwa" stawka_h godz_dzien dni_mies
if (args.Contains("income:add"))
{
    var idx = Array.IndexOf(args, "income:add");
    var name = args.ElementAtOrDefault(idx + 1) ?? "B2B";

    if (!decimal.TryParse(args.ElementAtOrDefault(idx + 2), NumberStyles.Float,
                          CultureInfo.InvariantCulture, out var rate))
    { Console.WriteLine("Błąd: podaj stawkę/h (np. 150 lub 150.5)."); return; }

    if (!decimal.TryParse(args.ElementAtOrDefault(idx + 3), NumberStyles.Float,
                          CultureInfo.InvariantCulture, out var hpd))
    { Console.WriteLine("Błąd: podaj godziny/dzień (np. 6)."); return; }

    if (!int.TryParse(args.ElementAtOrDefault(idx + 4), NumberStyles.Integer,
                      CultureInfo.InvariantCulture, out var dpm))
    { Console.WriteLine("Błąd: podaj dni w miesiącu (np. 20)."); return; }

    db.IncomeSources.Add(new IncomeSource
    {
        Name = name,
        Type = IncomeType.B2BHourly, // CLI dodaje B2B (formularz w MAUI ma też UoP)
        HourlyRate = rate,
        HoursPerDay = hpd,
        DaysPerMonth = dpm,
        B2B_ZusMonthly = 0m,
        B2B_PpeMonthly = 0m,
        B2BTaxMode = TaxMode.Ryczalt
    });
    await db.SaveChangesAsync();
    Console.WriteLine("Dodano źródło dochodu (B2B).");
    return;
}

// expense:add "Nazwa" 1800 0.23 50 20
if (args.Contains("expense:add"))
{
    var idx = Array.IndexOf(args, "expense:add");
    var name = args.ElementAtOrDefault(idx + 1) ?? "Wydatek";

    if (!decimal.TryParse(args.ElementAtOrDefault(idx + 2), NumberStyles.Float,
                          CultureInfo.InvariantCulture, out var net))
    { Console.WriteLine("Błąd: podaj kwotę netto (np. 1800)."); return; }

    if (!decimal.TryParse(args.ElementAtOrDefault(idx + 3), NumberStyles.Float,
                          CultureInfo.InvariantCulture, out var vatRate))
    { Console.WriteLine("Błąd: podaj stawkę VAT (np. 0.23)."); return; }

    if (!int.TryParse(args.ElementAtOrDefault(idx + 4), NumberStyles.Integer,
                      CultureInfo.InvariantCulture, out var dedPct))
    { Console.WriteLine("Błąd: podaj % odliczenia VAT (0/50/100)."); return; }

    if (!int.TryParse(args.ElementAtOrDefault(idx + 5), NumberStyles.Integer,
                      CultureInfo.InvariantCulture, out var dueDay))
    { Console.WriteLine("Błąd: podaj dzień miesiąca (1-31)."); return; }

    db.Expenses.Add(new Expense
    {
        Name = name,
        AmountNet = net,
        VatRate = vatRate,
        VatDeductiblePercent = dedPct,
        DueDay = dueDay
    });
    await db.SaveChangesAsync();
    Console.WriteLine("Dodano wydatek.");
    return;
}

if (args.Contains("list"))
{
    Console.WriteLine("Źródła dochodu:");
    foreach (var s in db.IncomeSources)
    {
        if (s.Type == IncomeType.B2BHourly)
            Console.WriteLine($"- {s.Name}: {s.HourlyRate} x {s.HoursPerDay}h, {s.DaysPerMonth} dni/mies (ZUS {s.B2B_ZusMonthly ?? 0}, PPE {s.B2B_PpeMonthly ?? 0})");
        else
            Console.WriteLine($"- {s.Name}: UoP brutto/mies {s.UoP_GrossMonthly ?? 0} (PPE {s.UoP_PpeMonthly ?? 0})");
    }

    Console.WriteLine("\nKoszty:");
    foreach (var e in db.Expenses)
        Console.WriteLine($"- {e.Name}: {e.AmountNet} NET, VAT {e.VatRate:P0}, {e.VatDeductiblePercent}% odlicz., dzień {e.DueDay}");
    return;
}

// build [--month yyyy-MM] [--csv "C:\temp\events.csv"]
if (args.Contains("build"))
{
    // ====== Wybrany miesiąc ======
    var defaultMonth = new DateOnly(DateTime.Today.Year, DateTime.Today.Month, 1);
    var monthFirst = ParseMonthArg(args, defaultMonth);
    var monthNextFirst = monthFirst.AddMonths(1);

    // ====== Dane wejściowe ======
    var sources = db.IncomeSources.ToList();
    var expenses = db.Expenses.ToList();

    if (sources.Count == 0)
    {
        Console.WriteLine("Brak źródeł dochodu. Dodaj dochód (B2B/UoP) i uruchom ponownie.");
        return;
    }

    // ====== Generacja przychodów ======
    var projection = new ProjectionService();
    var baseEvents = new List<TimelineEvent>();

    foreach (var s in sources)
        baseEvents.AddRange(projection.GenerateIncomeForMonth(s, monthFirst, settings.IsVatPayer));

    // Stałe koszty (z bazy)
    foreach (var e in expenses)
    {
        var day = Math.Clamp(e.DueDay, 1, DateTime.DaysInMonth(monthFirst.Year, monthFirst.Month));
        baseEvents.Add(new TimelineEvent
        {
            Date = new DateOnly(monthFirst.Year, monthFirst.Month, day),
            Kind = EventKind.Expense,
            Net = e.AmountNet,
            Vat = -Math.Round(e.AmountNet * e.VatRate * (e.VatDeductiblePercent / 100m), 2),
            Meta = e.Name
        });
    }

    // ====== Rozliczenia: VAT/PIT/ ZUS + PPE ======
    var settlement = new SettlementService();
    var settlementEvents = settlement.CreateMonthlySettlements(
        baseEvents,   // operacyjne zdarzenia miesiąca
        sources,      // wszystkie źródła (dla ZUS/PPE)
        settings,     // ustawienia globalne
        monthFirst    // pierwszy dzień miesiąca
    ).ToList();

    // ====== Zapis do bazy (nadpisz tylko ten miesiąc) ======
    var toRemove = db.Events.Where(e => e.Date >= monthFirst && e.Date < monthNextFirst);
    db.Events.RemoveRange(toRemove);
    await db.SaveChangesAsync();

    await db.Events.AddRangeAsync(baseEvents.Concat(settlementEvents));
    await db.SaveChangesAsync();

    // ====== Odczyt + opcjonalny CSV ======
    var events = db.Events
        .Where(e => e.Date >= monthFirst && e.Date < monthNextFirst)
        .OrderBy(e => e.Date).ThenBy(e => e.Kind)
        .ToList();

    var csvPath = ArgAfter(args, "--csv");
    if (!string.IsNullOrWhiteSpace(csvPath))
    {
        ExportCsv(events, csvPath!);
        Console.WriteLine($"Zapisano CSV: {csvPath}");
    }

    // ====== Wypisz w konsoli z saldem ======
    decimal saldo = 0;
    foreach (var e in events)
    {
        var delta = e.Kind == EventKind.Income ? e.Gross : -e.Net;
        saldo += delta;
        Console.WriteLine($"{e.Date:yyyy-MM-dd} | {e.Kind,-4} | NET {e.Net,9:F2} | VAT {e.Vat,8:F2} | GROSS {e.Gross,9:F2} | Δ {delta,9:F2} | Saldo: {saldo,10:F2} | {e.Meta}");
    }

    return;
}

// Jeśli dotarliśmy tutaj, nieznana komenda:
Console.WriteLine("Nieznana komenda. Użyj --help.");
