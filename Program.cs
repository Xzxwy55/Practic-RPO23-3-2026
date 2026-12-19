using CinemaWeb.Data;
using CinemaWeb.Models;
using CinemaWeb.Services;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using System.IO.Compression;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddDbContext<CinemaDb>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddSingleton<SeatHoldService>();
builder.Services.AddScoped<BookingService>();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes
        .Concat(new[] { "image/svg+xml", "application/json", "font/woff2" });
});

var app = builder.Build();


using (var scope = app.Services.CreateScope())
{
    DbSeeder.Seed(scope.ServiceProvider);
}

app.UseResponseCompression();


app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
        ctx.Context.Response.Headers["Cache-Control"] = "public,max-age=3600"
});

app.MapRazorPages();


app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));


app.MapGet("/api/movies", async (CinemaDb db) =>
{
    var movies = await db.Movies.AsNoTracking()
        .Where(m => !m.IsUpcoming)
        .OrderBy(m => m.Id)
        .ToListAsync();
    return Results.Ok(movies.Select(m => new
    {
        m.Id,
        m.Title,
        m.Genre,
        m.AgeRating,
        m.DurationMin,
        m.Description,
        m.IsPremiere,
        m.Year,
        m.Rating,
        poster = MovieMaps.Poster(m),
        trailerId = m.TrailerId
    }));
});

app.MapGet("/api/afisha", async (CinemaDb db, SeatHoldService holds, DateTime? date) =>
{
    var day = (date ?? CinemaTime.Today).Date;
    var now = CinemaTime.Now.AddMinutes(-10);

    var sessions = await db.Sessions.AsNoTracking()
        .Include(s => s.Hall)
        .Include(s => s.Movie)
        .Where(s => s.StartsAt.Date == day && s.StartsAt >= now)
        .OrderBy(s => s.StartsAt)
        .ToListAsync();

    var sessionIds = sessions.Select(s => s.Id).ToList();
    var taken = await db.BookingSeats.AsNoTracking()
        .Where(bs => sessionIds.Contains(bs.Booking!.SessionId)
                     && bs.Booking!.Status == BookingStatus.Active)
        .GroupBy(bs => bs.Booking!.SessionId)
        .Select(g => new { SessionId = g.Key, Count = g.Count() })
        .ToDictionaryAsync(x => x.SessionId, x => x.Count);

    var capacities = await db.Seats.AsNoTracking()
        .GroupBy(s => s.HallId)
        .Select(g => new { HallId = g.Key, Count = g.Count() })
        .ToDictionaryAsync(x => x.HallId, x => x.Count);

    var movies = sessions
    
        .GroupBy(s => s.MovieId)
        .OrderBy(g => g.Key)
        .Select(g =>
        {
            var m = g.First().Movie!;
            return new
            {
                m.Id,
                m.Title,
                m.Genre,
                m.AgeRating,
                m.DurationMin,
                m.Year,
                m.Rating,
                poster = MovieMaps.Poster(m),
                m.IsPremiere,
                sessions = g.OrderBy(s => s.StartsAt).Select(s => new
                {
                    s.Id,
                    time = s.StartsAt.ToString("HH:mm"),
                    hall = s.Hall!.Name,
                    s.Format,
                    s.PriceStandard,
                    s.PriceVip,
                    seatsFree = capacities.GetValueOrDefault(s.HallId)
                                  - taken.GetValueOrDefault(s.Id, 0)
                                  - holds.HeldSeatIds(s.Id).Count
                })
            };
        });

    return Results.Ok(new { date = day.ToString("yyyy-MM-dd"), movies });
});

app.MapGet("/api/sessions", async (CinemaDb db, SeatHoldService holds, int movieId, DateTime? date) =>
{
    var day = (date ?? CinemaTime.Today).Date;
    var now = CinemaTime.Now.AddMinutes(-10);

    var sessions = await db.Sessions.AsNoTracking()
        .Include(s => s.Hall)
        .Where(s => s.MovieId == movieId && s.StartsAt.Date == day && s.StartsAt >= now)
        .OrderBy(s => s.StartsAt)
        .ToListAsync();

    var sessionIds = sessions.Select(s => s.Id).ToList();
    var taken = await db.BookingSeats.AsNoTracking()
        .Where(bs => sessionIds.Contains(bs.Booking!.SessionId)
                     && bs.Booking!.Status == BookingStatus.Active)
        .GroupBy(bs => bs.Booking!.SessionId)
        .Select(g => new { SessionId = g.Key, Count = g.Count() })
        .ToDictionaryAsync(x => x.SessionId, x => x.Count);

    var capacities = await db.Seats.AsNoTracking()
        .GroupBy(s => s.HallId)
        .Select(g => new { HallId = g.Key, Count = g.Count() })
        .ToDictionaryAsync(x => x.HallId, x => x.Count);

    return Results.Ok(new
    {
        date = day.ToString("yyyy-MM-dd"),
        sessions = sessions.Select(s => new
        {
            s.Id,
            time = s.StartsAt.ToString("HH:mm"),
            hall = s.Hall!.Name,
            s.Format,
            s.PriceStandard,
            s.PriceVip,
            seatsFree = capacities.GetValueOrDefault(s.HallId)
                        - taken.GetValueOrDefault(s.Id, 0)
                        - holds.HeldSeatIds(s.Id).Count
        })
    });
});


app.MapGet("/api/seats/{id:int}", async (CinemaDb db, SeatHoldService holds, int id) =>
{
    var session = await db.Sessions.AsNoTracking()
        .Include(s => s.Movie)
        .Include(s => s.Hall!)
            .ThenInclude(h => h.Seats)
        .FirstOrDefaultAsync(s => s.Id == id);
    if (session is null)
        return Results.NotFound(new { error = "Сеанс не найден." });

    var takenIds = await db.BookingSeats.AsNoTracking()
        .Where(bs => bs.Booking!.SessionId == id && bs.Booking!.Status == BookingStatus.Active)
        .Select(bs => bs.SeatId)
        .ToListAsync();
    var taken = takenIds.ToHashSet();
    var held = holds.HeldSeatIds(id);

    return Results.Ok(new
    {
        session = new
        {
            id = session.Id,
            movieId = session.MovieId,
            movie = session.Movie!.Title,
            ageRating = session.Movie.AgeRating,
            date = session.StartsAt.ToString("yyyy-MM-dd"),
            when = session.StartsAt.ToString("d MMMM"),
            time = session.StartsAt.ToString("HH:mm"),
            hall = session.Hall!.Name,
            format = session.Format,
            priceStandard = session.PriceStandard,
            priceVip = session.PriceVip
        },
        rows = session.Hall.Seats
            .GroupBy(s => s.Row)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                row = g.Key,
                seats = g.OrderBy(s => s.Number).Select(s => new
                {
                    id = s.Id,
                    number = s.Number,
                    category = s.Category.ToString().ToLowerInvariant(),
                    price = s.Category == SeatCategory.Vip ? session.PriceVip : session.PriceStandard,
                    state = taken.Contains(s.Id) || held.Contains(s.Id) ? "occupied" : "free"
                })
            })
    });
});


app.MapPost("/api/holds", async (HoldRequest req, CinemaDb db, SeatHoldService holds) =>
{
    if (req.SessionId <= 0)
        return Results.BadRequest(new { error = "Не выбран сеанс." });
    if (req.SeatIds is null || req.SeatIds.Count == 0)
        return Results.BadRequest(new { error = "Не выбрано ни одного места." });
    if (req.SeatIds.Count > SeatHoldService.MaxSeatsPerBooking)
        return Results.BadRequest(new { error = $"За одну бронь можно занять не более {SeatHoldService.MaxSeatsPerBooking} мест." });

    var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == req.SessionId);
    if (session is null)
        return Results.NotFound(new { error = "Сеанс не найден." });
    if (session.StartsAt <= CinemaTime.Now)
        return Results.BadRequest(new { error = "Этот сеанс уже начался — выберите другое время." });

    var seatIds = req.SeatIds.Distinct().ToList();
    var hallSeatIds = await db.Seats.AsNoTracking()
        .Where(s => s.HallId == session.HallId)
        .Select(s => s.Id)
        .ToListAsync();
    if (seatIds.Any(id => !hallSeatIds.Contains(id)))
        return Results.BadRequest(new { error = "Некоторые места не относятся к залу этого сеанса." });

    var takenIds = await db.BookingSeats.AsNoTracking()
        .Where(bs => bs.Booking!.SessionId == session.Id && bs.Booking!.Status == BookingStatus.Active)
        .Select(bs => bs.SeatId)
        .ToListAsync();
    if (seatIds.Any(id => takenIds.Contains(id)))
        return Results.Conflict(new { error = "Кто-то уже занял эти места. Обновите схему зала и выберите другие." });

    if (seatIds.Any(id => holds.IsSeatHeld(session.Id, id)))
        return Results.Conflict(new { error = "Эти места временно удерживаются другим посетителем. Попробуйте позже или выберите другие места." });

    var hold = holds.Create(session.Id, seatIds);
    return Results.Ok(new
    {
        hold.HoldId,
        expiresInSeconds = (int)SeatHoldService.HoldDuration.TotalSeconds
    });
});


app.MapDelete("/api/holds/{holdId}", (string holdId, SeatHoldService holds) =>
{
    holds.Release(holdId);
    return Results.Ok(new { ok = true });
});


app.MapPost("/api/bookings", async (BookingRequest req, SeatHoldService holds, BookingService bookings) =>
{
    var errors = new Dictionary<string, string>();
    if (string.IsNullOrWhiteSpace(req.HoldId))
        errors["form"] = "Удержание мест не найдено. Выберите места заново.";
    if (string.IsNullOrWhiteSpace(req.Name) || !InputValidator.IsValidName(req.Name))
        errors["name"] = "Укажите ФИО (только буквы, от 2 до 100 символов).";
    if (string.IsNullOrWhiteSpace(req.Phone) || !InputValidator.IsValidPhone(req.Phone))
        errors["phone"] = "Укажите корректный телефон, например +7 (911) 123-45-67.";
    if (string.IsNullOrWhiteSpace(req.Email) || !InputValidator.IsValidEmail(req.Email))
        errors["email"] = "Укажите корректный e-mail.";

    if (errors.Count > 0)
        return Results.BadRequest(new { error = errors.Values.First(), errors });

    var result = await bookings.CreateFromHoldAsync(req.HoldId!, req.Name!, req.Phone!, req.Email!);
    if (!result.Ok || result.Booking is null)
        return Results.BadRequest(new { error = result.Error });

    var booking = result.Booking;
    return Results.Ok(new
    {
        code = booking.Code,
        total = booking.TotalAmount,
        customerName = booking.CustomerName,
        movie = booking.Session!.Movie!.Title,
        hall = booking.Session.Hall!.Name,
        format = booking.Session.Format,
        when = booking.Session.StartsAt.ToString("dd.MM.yyyy, HH:mm"),
        seats = booking.Seats.Select(bs => new
        {
            row = bs.Seat!.Row,
            number = bs.Seat.Number,
            category = bs.Seat.Category.ToString().ToLowerInvariant()
        })
    });
});

app.Run();


public record HoldRequest(int SessionId, List<int>? SeatIds);

public record BookingRequest(string? HoldId, string? Name, string? Phone, string? Email);

public static class MovieMaps
{
    public static string Poster(Movie m) => string.IsNullOrEmpty(m.PosterFile)
        ? $"/poster/{m.Id}"
        : $"/img/posters/{m.PosterFile}";
}
