using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using VetClinicApi.Data;
using VetClinicApi.Dtos;
using VetClinicApi.Models;
using System.Net;
using System.Net.Mail;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Default"))
           .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

var app = builder.Build();
JwtSecret = app.Configuration["JwtSecret"]
    ?? throw new InvalidOperationException("Не задан JwtSecret в secrets.json или переменных окружения");
app.UseDefaultFiles();
app.UseStaticFiles();

app.Use(async (context, next) =>
{
    await next();
    if (context.Request.Path.StartsWithSegments("/api") && context.Items["UserId"] is int userId)
    {
        try
        {
            using var scope = context.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.History.Add(new HistoryEntry
            {
                UserId = userId,
                Method = context.Request.Method,
                Endpoint = context.Request.Path + context.Request.QueryString
                           + (context.Items["LogNote"] is string note ? $" | {note}" : "")
                           + (context.Items["Action"] is string act ? ActionSep + act : ""),
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        catch { }
    }
});

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
    var hasPhoto = db.Database.SqlQueryRaw<int>(
     "SELECT COUNT(*) AS Value FROM pragma_table_info('Patients') WHERE name = 'Photo'").AsEnumerable().FirstOrDefault() > 0;
    if (!hasPhoto)
        db.Database.ExecuteSqlRaw("ALTER TABLE Patients ADD COLUMN Photo TEXT NOT NULL DEFAULT ''");
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS DoctorDefaultHours (DoctorId INTEGER PRIMARY KEY, Hours TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS ScheduleDaysInit (DoctorId INTEGER NOT NULL, Date TEXT NOT NULL, PRIMARY KEY (DoctorId, Date));
        CREATE TABLE IF NOT EXISTS Vaccinations (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            PatientId INTEGER NOT NULL,
            VaccineName TEXT NOT NULL,
            DateGiven TEXT NOT NULL,
            NextDueDate TEXT NOT NULL,
            Notes TEXT NOT NULL DEFAULT ''
        );
        CREATE TABLE IF NOT EXISTS RecordBilling (
            RecordId INTEGER PRIMARY KEY,
            Services TEXT NOT NULL DEFAULT '',
            TotalCost REAL NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS PasswordResetCodes (
            Login TEXT PRIMARY KEY,
            Code TEXT NOT NULL,
            ExpiresAt TEXT NOT NULL
        );
    ");
    db.Database.ExecuteSqlRaw("UPDATE Appointments SET Complaints = '' WHERE Complaints = 'Запись через веб-интерфейс'");
    SeedAdmin(db, app.Configuration);
    EnsureUpcomingScheduleForAllDoctors(db);
}

static string HashPassword(string password)
{
    using var sha = SHA256.Create();
    return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(password)));
}
static bool VerifyPassword(string? password, string? hash) =>
    CryptographicOperations.FixedTimeEquals(
        Encoding.ASCII.GetBytes(HashPassword(password ?? "")),
        Encoding.ASCII.GetBytes(hash ?? ""));

static bool ValidDate(string? d) => DateOnly.TryParseExact(d, "yyyy-MM-dd", out _);
static bool ValidTime(string? t) => TimeOnly.TryParseExact(t, "HH:mm", out _);
static bool IsPast(string date, string time) =>
    DateTime.TryParseExact($"{date} {time}", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
    && dt <= DateTime.Now;

static string GetVaxStatus(string nextDueDate)
{
    if (!DateOnly.TryParseExact(nextDueDate, "yyyy-MM-dd", out var due)) return "Ok";
    var today = DateOnly.FromDateTime(DateTime.Now);
    if (due < today) return "Expired";
    if (due <= today.AddDays(14)) return "Soon";
    return "Ok";
}

static void AutoCompletePastAppointments(AppDbContext db)
{

}

static string GetDoctorTemplate(AppDbContext db, int doctorId)
{
    var list = db.Database.SqlQueryRaw<string>(
        "SELECT Hours AS Value FROM DoctorDefaultHours WHERE DoctorId = {0}", doctorId).ToList();
    return list.FirstOrDefault() ?? DefaultDailyHours;
}

static void EnsureDoctorDateSlots(AppDbContext db, int doctorId, string date)
{
    if (!ValidDate(date)) return;
    var alreadyInit = db.Database.SqlQueryRaw<int>(
        "SELECT COUNT(*) AS Value FROM ScheduleDaysInit WHERE DoctorId = {0} AND Date = {1}",
        doctorId, date).FirstOrDefault() > 0;
    if (alreadyInit) return;

    var hours = GetDoctorTemplate(db, doctorId)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(ValidTime).Distinct().ToList();

    var existingTimes = db.ScheduleSlots
        .Where(s => s.DoctorId == doctorId && s.Date == date)
        .Select(s => s.Time).ToHashSet();

    foreach (var time in hours)
    {
        if (!existingTimes.Contains(time))
            db.ScheduleSlots.Add(new ScheduleSlot { DoctorId = doctorId, Date = date, Time = time, Available = true });
    }
    db.SaveChanges();
    db.Database.ExecuteSqlRaw("INSERT OR IGNORE INTO ScheduleDaysInit (DoctorId, Date) VALUES ({0}, {1})", doctorId, date);
}

static void EnsureUpcomingScheduleForAllDoctors(AppDbContext db, int? doctorId = null, string? date = null)
{
    var docIds = db.Users
        .Where(u => u.Role == "Doctor" && !u.IsBlocked && (!doctorId.HasValue || u.Id == doctorId.Value))
        .Select(u => u.Id).ToList();

    var dates = new List<string>();
    if (!string.IsNullOrWhiteSpace(date) && ValidDate(date)) dates.Add(date);
    else for (int i = 0; i < 7; i++) dates.Add(DateTime.Now.Date.AddDays(i).ToString("yyyy-MM-dd"));

    foreach (var dId in docIds)
        foreach (var dt in dates)
            EnsureDoctorDateSlots(db, dId, dt);
}

static void SeedAdmin(AppDbContext db, IConfiguration config)
{
    var admins = config.GetSection("SeedAdmins").Get<List<SeedAdminConfig>>();
    if (admins is null || admins.Count == 0) return;

    foreach (var a in admins)
    {
        if (string.IsNullOrWhiteSpace(a.Login) || string.IsNullOrWhiteSpace(a.Password))
            continue;

        if (!db.Users.Any(u => u.Login == a.Login))
        {
            db.Users.Add(new User
            {
                Login = a.Login.Trim(),
                PasswordHash = HashPassword(a.Password),
                Role = "Admin",
                FullName = string.IsNullOrWhiteSpace(a.FullName) ? a.Login : a.FullName.Trim()
            });
        }
    }

    db.SaveChanges();
}

static IResult Success(object? data = null, string message = "OK") =>
    Results.Json(new { status = "success", message, data });

static IResult Fail(int code, string message, object? details = null) =>
    Results.Json(new { status = "error", message, details }, statusCode: code);

static string Base64UrlEncode(byte[] bytes) =>
    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

static byte[] Base64UrlDecode(string input)
{
    var s = input.Replace('-', '+').Replace('_', '/');
    switch (s.Length % 4)
    {
        case 2: s += "=="; break;
        case 3: s += "="; break;
    }
    return Convert.FromBase64String(s);
}

static string GenerateJwt(User u, string secret)
{
    var headerJson = JsonSerializer.Serialize(new { alg = "HS256", typ = "JWT" });
    var exp = DateTimeOffset.UtcNow.AddHours(JwtLifetimeHours).ToUnixTimeSeconds();
    var payloadJson = JsonSerializer.Serialize(new
    {
        sub = u.Id,
        login = u.Login,
        role = u.Role,
        exp
    });

    var header = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
    var payload = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
    var unsignedToken = $"{header}.{payload}";

    using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
    var signature = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(unsignedToken)));
    return $"{unsignedToken}.{signature}";
}

static int? ValidateJwt(string token, string secret)
{
    var parts = token.Split('.');
    if (parts.Length != 3) return null;

    try
    {
        var unsignedToken = $"{parts[0]}.{parts[1]}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expectedSig = hmac.ComputeHash(Encoding.UTF8.GetBytes(unsignedToken));
        var actualSig = Base64UrlDecode(parts[2]);

        if (!CryptographicOperations.FixedTimeEquals(expectedSig, actualSig))
            return null;

        var payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
        using var doc = JsonDocument.Parse(payloadJson);
        var root = doc.RootElement;

        if (!root.TryGetProperty("exp", out var expEl) || expEl.GetInt64() < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return null;

        if (!root.TryGetProperty("sub", out var subEl) || !subEl.TryGetInt32(out var userId))
            return null;

        return userId;
    }
    catch
    {
        return null;
    }
}

static object Session(User u, AppDbContext db)
{
    var name = u.FullName;
    if (string.IsNullOrWhiteSpace(name) && u.Role == "Client")
    {
        var owner = db.Owners.FirstOrDefault(o => o.UserId == u.Id);
        if (owner != null && !string.IsNullOrWhiteSpace(owner.FullName)) name = owner.FullName;
    }
    if (string.IsNullOrWhiteSpace(name)) name = u.Login;
    return new { u.Id, u.Login, u.Role, FullName = name, token = GenerateJwt(u, JwtSecret) };
}

static User? Auth(HttpContext c, AppDbContext db)
{
    var authHeader = c.Request.Headers["Authorization"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        return null;

    var token = authHeader["Bearer ".Length..].Trim();
    var id = ValidateJwt(token, JwtSecret);
    if (id is null) return null;

    var u = db.Users.Find(id.Value);
    if (u is null || u.IsBlocked) return null;
    c.Items["UserId"] = u.Id;
    return u;
}

static IResult? Check(HttpContext c, AppDbContext db, out User u, params string[] roles)
{
    u = Auth(c, db)!;
    if (u is null) return Fail(401, "Требуется авторизация");
    if (roles.Length > 0 && !roles.Contains(u.Role)) return Fail(403, "Недостаточно прав");
    return null;
}

static bool CanSee(AppDbContext db, User u, Patient p) =>
    u.Role != "Client" || db.Owners.Any(o => o.Id == p.OwnerId && o.UserId == u.Id);
// Аутентификация и восстановление пароля
app.MapPost("/api/auth/login", (LoginDto dto, AppDbContext db, HttpContext c) =>
{
    var user = db.Users.FirstOrDefault(u => u.Login == dto.Login);
    if (user is null || !VerifyPassword(dto.Password, user.PasswordHash)) return Fail(401, "Неверный логин или пароль");
    if (user.IsBlocked) return Fail(403, "Учётная запись заблокирована");
    c.Items["UserId"] = user.Id;
    c.Items["Action"] = "Вход в систему";
    return Success(Session(user, db), "Авторизация успешна");
});
(bool smtpSent, object mailPreview) SendClinicEmail(string toEmail, string subject, string bodyText)
{
    var smtpUser = !string.IsNullOrWhiteSpace(app.Configuration["SmtpUser"]) ? app.Configuration["SmtpUser"]! : SmtpUser;
    var smtpPass = !string.IsNullOrWhiteSpace(app.Configuration["SmtpPass"]) ? app.Configuration["SmtpPass"]! : SmtpPass;

    bool sent = false;
    if (!string.IsNullOrWhiteSpace(smtpUser) && !string.IsNullOrWhiteSpace(smtpPass))
    {
        try
        {
            using var client = new SmtpClient(SmtpHost, SmtpPort)
            {
                Credentials = new NetworkCredential(smtpUser, smtpPass),
                EnableSsl = true
            };
            var msg = new MailMessage(smtpUser, toEmail, subject, bodyText);
            client.Send(msg);
            sent = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SMTP Error]: {ex.Message}");
        }
    }
    Console.WriteLine($"\n=== ПИСЬМО НА ПОЧТУ: {toEmail} ===\nТема: {subject}\n{bodyText}\n===================================\n");
    return (sent, new { to = toEmail, subject, body = bodyText, smtpSent = sent });
}

app.MapPost("/api/auth/register", (RegisterExtendedDto dto, AppDbContext db, HttpContext c) =>
{
    if (string.IsNullOrWhiteSpace(dto.Login) || string.IsNullOrWhiteSpace(dto.Password))
        return Fail(400, "Логин и пароль обязательны");
    if (string.IsNullOrWhiteSpace(dto.Email) || !dto.Email.Contains('@') || !dto.Email.Contains('.'))
        return Fail(400, "Укажите корректный Email для привязки к аккаунту");
    if (dto.Password.Length < 4) return Fail(400, "Пароль минимум 4 символа");
    if (db.Users.Any(u => u.Login == dto.Login.Trim())) return Fail(409, "Пользователь уже существует");

    var user = new User { Login = dto.Login.Trim(), PasswordHash = HashPassword(dto.Password), Role = "Client" };
    db.Users.Add(user);
    db.SaveChanges();

    db.Owners.Add(new Owner
    {
        UserId = user.Id,
        FullName = user.Login,
        Email = dto.Email.Trim(),
        Phone = "—",
        Address = "—"
    });
    db.SaveChanges();

    c.Items["UserId"] = user.Id;
    c.Items["Action"] = "Регистрация в системе";
    return Success(Session(user, db), "Клиент зарегистрирован");
});

app.MapPost("/api/auth/forgot-password/request-code", (ForgotRequestDto dto, AppDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(dto.Login) || string.IsNullOrWhiteSpace(dto.Email))
        return Fail(400, "Введите ваш логин и Email");

    var login = dto.Login.Trim();
    var email = dto.Email.Trim();
    var user = db.Users.FirstOrDefault(u => u.Login == login);
    if (user is null) return Fail(404, "Пользователь с таким логином не найден");
    if (user.IsBlocked) return Fail(403, "Учётная запись заблокирована");

    var owner = db.Owners.FirstOrDefault(o => o.UserId == user.Id);
    string? boundEmail = owner != null && Filled(owner.Email) ? owner.Email.Trim() : null;
    if (user.Role == "Admin" && boundEmail == null) boundEmail = "admin@vetclinic.ru";

    if (string.IsNullOrWhiteSpace(boundEmail))
        return Fail(400, "К этому аккаунту не привязан Email в профиле. Сброс невозможен.");

    if (!string.Equals(boundEmail, email, StringComparison.OrdinalIgnoreCase))
        return Fail(400, "Указанный Email не совпадает с почтой, привязанной к этому аккаунту!");

    var code = Random.Shared.Next(100000, 999999).ToString();
    var expires = DateTime.UtcNow.AddMinutes(10).ToString("O");

    db.Database.ExecuteSqlRaw(
        "INSERT INTO PasswordResetCodes (Login, Code, ExpiresAt) VALUES ({0}, {1}, {2}) ON CONFLICT(Login) DO UPDATE SET Code = {1}, ExpiresAt = {2}",
        user.Login, code, expires);

    var (_, mailPreview) = SendClinicEmail(
        boundEmail,
        "🐾 ВетКлиника — Код подтверждения для сброса пароля",
        $"Здравствуйте!\n\nВаш одноразовый код для восстановления пароля учетной записи «{user.Login}»: {code}\n\nКод действителен в течение 10 минут. Никому не сообщайте его.");

    return Success(null, $"Код подтверждения отправлен на {boundEmail}");
});

app.MapPost("/api/auth/forgot-password/confirm", (ForgotConfirmDto dto, AppDbContext db, HttpContext c) =>
{
    if (string.IsNullOrWhiteSpace(dto.Login) || string.IsNullOrWhiteSpace(dto.Code) || string.IsNullOrWhiteSpace(dto.NewPassword))
        return Fail(400, "Заполните код из письма и новый пароль");
    if (dto.NewPassword.Length < 4)
        return Fail(400, "Новый пароль должен содержать минимум 4 символа");

    var login = dto.Login.Trim();
    var user = db.Users.FirstOrDefault(u => u.Login == login);
    if (user is null) return Fail(404, "Пользователь не найден");

    var row = db.Database.SqlQueryRaw<ResetCodeRow>(
        "SELECT Login, Code, ExpiresAt FROM PasswordResetCodes WHERE Login = {0}", login).FirstOrDefault();

    if (row is null || row.Code != dto.Code.Trim())
        return Fail(400, "Неверный 6-значный код подтверждения!");

    if (DateTime.TryParse(row.ExpiresAt, null, DateTimeStyles.RoundtripKind, out var exp) && exp < DateTime.UtcNow)
        return Fail(400, "Срок действия кода истёк. Запросите новый код.");

    user.PasswordHash = HashPassword(dto.NewPassword);
    db.SaveChanges();
    db.Database.ExecuteSqlRaw("DELETE FROM PasswordResetCodes WHERE Login = {0}", login);

    c.Items["UserId"] = user.Id;
    c.Items["Action"] = "Восстановление пароля по коду из Email";
    return Success(null, "Пароль успешно изменён! Теперь вы можете войти.");
});
app.MapPatch("/api/auth/password", (ChangePasswordDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    if (!VerifyPassword(dto.OldPassword, u.PasswordHash)) return Fail(400, "Старый пароль неверен");
    if (string.IsNullOrWhiteSpace(dto.NewPassword) || dto.NewPassword.Length < 4)
        return Fail(400, "Новый пароль минимум 4 символа");
    u.PasswordHash = HashPassword(dto.NewPassword);
    db.SaveChanges();

    var owner = db.Owners.FirstOrDefault(o => o.UserId == u.Id);
    object? mailPreview = null;
    if (owner != null && Filled(owner.Email))
    {
        (_, mailPreview) = SendClinicEmail(
            owner.Email,
            "🐾 ВетКлиника — Пароль вашего аккаунта изменён",
            $"Здравствуйте, {owner.FullName}!\n\nПароль от вашей учётной записи «{u.Login}» в системе ВетКлиника был успешно изменён ({DateTime.Now:dd.MM.yyyy HH:mm}).");
    }

    c.Items["Action"] = "Смена пароля";
    return Success(new { session = Session(u, db), mailPreview }, "Пароль изменён, уведомление отправлено на почту");
});


// Сотрудники
app.MapPost("/api/users", (CreateUserDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _, "Admin"); if (deny != null) return deny;
    if (dto.Role is not ("Doctor" or "Registrar")) return Fail(400, "Допустимые роли: Doctor, Registrar");
    if (string.IsNullOrWhiteSpace(dto.Login) || string.IsNullOrWhiteSpace(dto.Password)) return Fail(400, "Логин и пароль обязательны");
    if (string.IsNullOrWhiteSpace(dto.FullName)) return Fail(400, "ФИО обязательно для заполнения");
    if (db.Users.Any(u => u.Login == dto.Login)) return Fail(409, "Пользователь уже существует");

    var user = new User { Login = dto.Login.Trim(), PasswordHash = HashPassword(dto.Password), Role = dto.Role, FullName = dto.FullName.Trim() };
    db.Users.Add(user);
    db.SaveChanges();
    if (user.Role == "Doctor") EnsureUpcomingScheduleForAllDoctors(db, user.Id);
    return Success(new { user.Id, user.Login, user.Role, user.FullName }, $"Сотрудник {user.FullName} создан");
});

app.MapGet("/api/users", (AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _, "Admin"); if (deny != null) return deny;
    return Success(db.Users.Select(u => new { u.Id, u.Login, u.Role, u.IsBlocked, u.FullName, u.CreatedAt }).ToList());
});

app.MapGet("/api/doctors", (AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _); if (deny != null) return deny;
    return Success(db.Users.Where(u => u.Role == "Doctor" && !u.IsBlocked).Select(u => new { u.Id, name = string.IsNullOrEmpty(u.FullName) ? u.Login : u.FullName }).ToList());
});

app.MapPatch("/api/users/{id:int}", (int id, UpdateUserDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var me, "Admin"); if (deny != null) return deny;
    var t = db.Users.Find(id);
    if (t is null) return Fail(404, "Пользователь не найден");
    if (t.Role == "Admin") return Fail(403, "Учётные записи администраторов не редактируются");

    if (!string.IsNullOrWhiteSpace(dto.Login) && dto.Login != t.Login)
    {
        if (db.Users.Any(x => x.Login == dto.Login)) return Fail(409, "Логин занят");
        t.Login = dto.Login.Trim();
    }
    if (!string.IsNullOrWhiteSpace(dto.FullName)) t.FullName = dto.FullName.Trim();
    if (!string.IsNullOrWhiteSpace(dto.Password)) t.PasswordHash = HashPassword(dto.Password);
    if (dto.Role is "Doctor" or "Registrar" && t.Role != "Client" && t.Role != "Admin") t.Role = dto.Role;
    if (dto.IsBlocked is bool b)
    {
        if (t.Id == me.Id) return Fail(400, "Нельзя блокировать самого себя");
        t.IsBlocked = b;
    }
    db.SaveChanges();
    return Success(new { t.Id, t.Login, t.Role, t.IsBlocked, t.FullName }, "Учётная запись обновлена");
});

app.MapDelete("/api/users/{id:int}", (int id, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var me, "Admin"); if (deny != null) return deny;
    if (id == me.Id) return Fail(400, "Нельзя удалить самого себя");
    var user = db.Users.Find(id);
    if (user is null) return Fail(404, "Пользователь не найден");
    if (user.Role is not ("Doctor" or "Registrar")) return Fail(403, "Удалять можно только сотрудников");
    if (user.Role == "Doctor")
    {
        if (db.Appointments.Any(a => a.DoctorId == id && a.Status == "Active"))
            return Fail(409, "У врача есть активные записи — перенесите или отмените их");
        if (db.MedicalRecords.Any(r => r.DoctorId == id))
            return Fail(409, "Врач фигурирует в медкартах — заблокируйте учётную запись вместо удаления");
        db.ScheduleSlots.RemoveRange(db.ScheduleSlots.Where(s => s.DoctorId == id));
        db.Appointments.RemoveRange(db.Appointments.Where(a => a.DoctorId == id));
        db.Database.ExecuteSqlRaw("DELETE FROM DoctorDefaultHours WHERE DoctorId = {0}", id);
        db.Database.ExecuteSqlRaw("DELETE FROM ScheduleDaysInit WHERE DoctorId = {0}", id);
    }
    db.History.RemoveRange(db.History.Where(h => h.UserId == id));
    db.Users.Remove(user);
    db.SaveChanges();
    return Success(null, "Пользователь удалён");
});

// Пациенты и статус вакцинации
app.MapGet("/api/patients", (int? ownerId, string? species, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    var q = db.Patients.AsQueryable();
    if (u.Role == "Client") q = q.Where(p => db.Owners.Any(o => o.Id == p.OwnerId && o.UserId == u.Id));
    if (ownerId.HasValue) q = q.Where(p => p.OwnerId == ownerId);
    if (!string.IsNullOrWhiteSpace(species)) q = q.Where(p => p.Species == species);

    var allVax = db.Database.SqlQueryRaw<VaccinationRow>(
        "SELECT Id, PatientId, VaccineName, DateGiven, NextDueDate, Notes FROM Vaccinations").ToList();

    var list = q.ToList().Select(p =>
    {
        var pVax = allVax.Where(v => v.PatientId == p.Id).ToList();
        string vaxStatus = "None";
        if (pVax.Count > 0)
        {
            var statuses = pVax.Select(v => GetVaxStatus(v.NextDueDate)).ToList();
            if (statuses.Contains("Expired")) vaxStatus = "Expired";
            else if (statuses.Contains("Soon")) vaxStatus = "Soon";
            else vaxStatus = "Ok";
        }
        return new
        {
            patient = p,
            owner = db.Owners.FirstOrDefault(o => o.Id == p.OwnerId),
            recordsCount = db.MedicalRecords.Count(r => r.PatientId == p.Id),
            vaxStatus,
            vaxCount = pVax.Count
        };
    }).ToList();

    return Success(list);
});

app.MapPost("/api/patients", (PatientDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Species))
        return Fail(400, "Кличка и вид обязательны");
    if (dto.Age < 0 || dto.Weight < 0) return Fail(400, "Возраст и вес не могут быть отрицательными");

    Owner? owner;
    if (u.Role == "Client")
    {
        owner = db.Owners.FirstOrDefault(o => o.UserId == u.Id);
        if (owner is null)
        {
            owner = new Owner
            {
                UserId = u.Id,
                FullName = string.IsNullOrWhiteSpace(dto.OwnerFullName) ? u.Login : dto.OwnerFullName,
                Phone = dto.OwnerPhone ?? "—",
                Email = dto.OwnerEmail ?? "—",
                Address = dto.OwnerAddress ?? "—"
            };
            db.Owners.Add(owner);
            db.SaveChanges();
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(dto.OwnerFullName)) owner.FullName = dto.OwnerFullName;
            if (!string.IsNullOrWhiteSpace(dto.OwnerPhone)) owner.Phone = dto.OwnerPhone;
            if (!string.IsNullOrWhiteSpace(dto.OwnerEmail)) owner.Email = dto.OwnerEmail;
            if (!string.IsNullOrWhiteSpace(dto.OwnerAddress)) owner.Address = dto.OwnerAddress;
        }
    }
    else if (u.Role == "Doctor") return Fail(403, "Врач не добавляет пациентов");
    else if (dto.OwnerId.HasValue)
    {
        owner = db.Owners.Find(dto.OwnerId.Value);
        if (owner is null) return Fail(404, "Владелец не найден");
    }
    else
    {
        if (string.IsNullOrWhiteSpace(dto.OwnerFullName)) return Fail(400, "Укажите ФИО владельца");
        owner = new Owner { FullName = dto.OwnerFullName, Phone = dto.OwnerPhone ?? "—", Email = dto.OwnerEmail ?? "—", Address = dto.OwnerAddress ?? "—" };
        db.Owners.Add(owner);
        db.SaveChanges();
    }

    var patient = new Patient
    {
        OwnerId = owner.Id,
        Name = dto.Name,
        Species = dto.Species,
        Breed = dto.Breed ?? "",
        Age = dto.Age ?? 0,
        Weight = dto.Weight ?? 0,
        Notes = dto.Notes ?? "",
        Photo = dto.Photo ?? "",
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };
    db.Patients.Add(patient);
    db.SaveChanges();
    c.Items["Action"] = $"Добавлен питомец «{patient.Name}» ({patient.Species})";
    return Success(new { patient, owner }, "Пациент добавлен");
});

app.MapPatch("/api/patients/{id:int}", (int id, PatientDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    var p = db.Patients.Find(id);
    if (p is null) return Fail(404, "Пациент не найден");
    if (!CanSee(db, u, p)) return Fail(403, "Это не ваш питомец");
    if (u.Role == "Doctor") return Fail(403, "Врач не редактирует карточку пациента");
    if (dto.Age < 0 || dto.Weight < 0) return Fail(400, "Возраст и вес не могут быть отрицательными");

    if (!string.IsNullOrWhiteSpace(dto.Name)) p.Name = dto.Name;
    if (!string.IsNullOrWhiteSpace(dto.Species)) p.Species = dto.Species;
    if (dto.Breed != null) p.Breed = dto.Breed;
    if (dto.Age.HasValue) p.Age = dto.Age.Value;
    if (dto.Weight.HasValue) p.Weight = dto.Weight.Value;
    if (dto.Notes != null) p.Notes = dto.Notes;
    if (dto.Photo != null) p.Photo = dto.Photo;
    p.UpdatedAt = DateTime.UtcNow;
    db.SaveChanges();
    c.Items["Action"] = $"Изменены данные питомца «{p.Name}»";
    return Success(p, "Данные пациента обновлены");
});

app.MapDelete("/api/patients/{id:int}", (int id, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    var p = db.Patients.Find(id);
    if (p is null) return Fail(404, "Пациент не найден");
    if (!CanSee(db, u, p)) return Fail(403, "Это не ваш питомец");
    if (u.Role == "Doctor") return Fail(403, "Недостаточно прав");

    foreach (var a in db.Appointments.Where(a => a.PatientId == id && a.Status == "Active").ToList())
    {
        var s = db.ScheduleSlots.FirstOrDefault(x => x.DoctorId == a.DoctorId && x.Date == a.Date && x.Time == a.Time);
        if (s != null) s.Available = true;
    }
    db.Appointments.RemoveRange(db.Appointments.Where(a => a.PatientId == id));
    db.MedicalRecords.RemoveRange(db.MedicalRecords.Where(r => r.PatientId == id));
    db.Database.ExecuteSqlRaw("DELETE FROM Vaccinations WHERE PatientId = {0}", id);
    db.Patients.Remove(p);
    db.SaveChanges();
    c.Items["Action"] = $"Удалена карточка питомца «{p.Name}»";
    return Success(null, "Пациент удалён");
});

// Вакцинация
app.MapGet("/api/vaccinations/{patientId:int}", (int patientId, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    var p = db.Patients.Find(patientId);
    if (p is null) return Fail(404, "Пациент не найден");
    if (!CanSee(db, u, p)) return Fail(403, "Нет доступа");

    var list = db.Database.SqlQueryRaw<VaccinationRow>(
        "SELECT Id, PatientId, VaccineName, DateGiven, NextDueDate, Notes FROM Vaccinations WHERE PatientId = {0} ORDER BY NextDueDate ASC",
        patientId).ToList()
        .Select(v => new { v.Id, v.PatientId, v.VaccineName, v.DateGiven, v.NextDueDate, v.Notes, status = GetVaxStatus(v.NextDueDate) })
        .ToList();
    return Success(list);
});

app.MapPost("/api/vaccinations", (VaccinationDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _, "Doctor", "Admin"); if (deny != null) return deny;
    var p = db.Patients.Find(dto.PatientId);
    if (p is null) return Fail(404, "Пациент не найден");
    if (string.IsNullOrWhiteSpace(dto.VaccineName) || !ValidDate(dto.DateGiven) || !ValidDate(dto.NextDueDate))
        return Fail(400, "Укажите название вакцины, дату проведения и дату следующей прививки");

    db.Database.ExecuteSqlRaw(
        "INSERT INTO Vaccinations (PatientId, VaccineName, DateGiven, NextDueDate, Notes) VALUES ({0}, {1}, {2}, {3}, {4})",
        dto.PatientId, dto.VaccineName.Trim(), dto.DateGiven, dto.NextDueDate, dto.Notes?.Trim() ?? "");

    c.Items["Action"] = $"Врач добавил прививку «{dto.VaccineName}» питомцу «{p.Name}»";
    return Success(null, "Запись о вакцинации добавлена");
});

app.MapDelete("/api/vaccinations/{id:int}", (int id, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _, "Doctor", "Admin"); if (deny != null) return deny;
    db.Database.ExecuteSqlRaw("DELETE FROM Vaccinations WHERE Id = {0}", id);
    return Success(null, "Прививка удалена");
});

// Записи на приём
app.MapGet("/api/schedule/free-slots", (int? doctorId, string? date, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _); if (deny != null) return deny;
    if (!ValidDate(date)) return Fail(400, "Укажите дату в формате гггг-мм-дд");

    AutoCompletePastAppointments(db);
    EnsureUpcomingScheduleForAllDoctors(db, doctorId, date);

    var q = db.ScheduleSlots.Where(s => s.Date == date && s.Available
        && db.Users.Any(d => d.Id == s.DoctorId && d.Role == "Doctor" && !d.IsBlocked));
    if (doctorId.HasValue) q = q.Where(s => s.DoctorId == doctorId);
    var slots = q.OrderBy(s => s.Time).Select(s => new
    {
        s.Id,
        s.DoctorId,
        s.Date,
        s.Time,
        s.Available,
        doctorName = db.Users.Where(d => d.Id == s.DoctorId).Select(d => string.IsNullOrEmpty(d.FullName) ? d.Login : d.FullName).FirstOrDefault()
    }).ToList();
    return Success(slots.Where(s => !IsPast(s.Date, s.Time)).ToList());
});

app.MapGet("/api/appointments", (int? doctorId, string? date, int? patientId, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;

    var q = db.Appointments.AsQueryable();
    if (u.Role == "Client")
        q = q.Where(a => db.Patients.Any(p => p.Id == a.PatientId && db.Owners.Any(o => o.Id == p.OwnerId && o.UserId == u.Id)));
    if (u.Role == "Doctor") q = q.Where(a => a.DoctorId == u.Id);
    if (doctorId.HasValue) q = q.Where(a => a.DoctorId == doctorId);
    if (!string.IsNullOrWhiteSpace(date)) q = q.Where(a => a.Date == date);
    if (patientId.HasValue) q = q.Where(a => a.PatientId == patientId);

    var res = q.OrderBy(a => a.Date).ThenBy(a => a.Time).ToList().Select(a => new
    {
        appointment = a,
        isPast = IsPast(a.Date, a.Time),
        patientName = db.Patients.Where(p => p.Id == a.PatientId).Select(p => p.Name).FirstOrDefault(),
        doctorName = db.Users.Where(d => d.Id == a.DoctorId).Select(d => string.IsNullOrEmpty(d.FullName) ? d.Login : d.FullName).FirstOrDefault()
    }).ToList();
    return Success(res);
});

app.MapPost("/api/appointments", (AppointmentDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    if (u.Role == "Doctor") return Fail(403, "Врач не создаёт записи");
    if (u.Role == "Client" && !ProfileComplete(db.Owners.FirstOrDefault(o => o.UserId == u.Id), u))
        return Fail(400, "Сначала заполните персональные данные в профиле");
    if (!ValidDate(dto.Date) || !ValidTime(dto.Time)) return Fail(400, "Дата и время обязательны");
    if (IsPast(dto.Date, dto.Time)) return Fail(400, "Этот слот уже завершён, запись невозможна");

    var patient = db.Patients.Find(dto.PatientId);
    if (patient is null) return Fail(404, "Пациент не найден");
    if (!CanSee(db, u, patient)) return Fail(403, "Это не ваш питомец");
    if (!db.Users.Any(d => d.Id == dto.DoctorId && d.Role == "Doctor" && !d.IsBlocked)) return Fail(404, "Врач не найден");

    EnsureDoctorDateSlots(db, dto.DoctorId, dto.Date);

    var slot = db.ScheduleSlots.FirstOrDefault(s => s.DoctorId == dto.DoctorId && s.Date == dto.Date && s.Time == dto.Time);
    var busy = db.Appointments.Any(a => a.DoctorId == dto.DoctorId && a.Date == dto.Date && a.Time == dto.Time && a.Status == "Active");
    if (slot is null || !slot.Available || busy)
    {
        var free = db.ScheduleSlots.Where(s => s.DoctorId == dto.DoctorId && s.Date == dto.Date && s.Available)
            .ToList().Where(s => !IsPast(s.Date, s.Time)).Select(s => s.Time).ToList();
        return Fail(409, slot is null ? "Врач не принимает в это время" : "Выбранное время уже занято", new { freeSlots = free });
    }

    var appt = new Appointment { DoctorId = dto.DoctorId, PatientId = dto.PatientId, Date = dto.Date, Time = dto.Time, Complaints = dto.Complaints ?? "", Status = "Active" };
    db.Appointments.Add(appt);
    slot.Available = false;
    db.SaveChanges();
    c.Items["Action"] = $"Запись питомца «{patient.Name}» к врачу {DocName(db, appt.DoctorId)} на {FmtDate(appt.Date)} в {appt.Time}";
    return Success(appt, "Запись успешно создана");
});

app.MapPatch("/api/appointments/{id:int}", (int id, AppointmentPatchDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u, "Admin", "Registrar", "Doctor"); if (deny != null) return deny;
    var a = db.Appointments.Find(id);
    if (a is null) return Fail(404, "Запись не найдена");
    if (u.Role == "Doctor" && a.DoctorId != u.Id) return Fail(403, "Это запись другого врача");

    if (dto.Status != null)
    {
        if (dto.Status is not ("Completed" or "Cancelled" or "Active"))
            return Fail(400, "Допустимые статусы: Active, Completed, Cancelled");

        var slot = db.ScheduleSlots.FirstOrDefault(s => s.DoctorId == a.DoctorId && s.Date == a.Date && s.Time == a.Time);
        a.Status = dto.Status;

        if (dto.Status == "Cancelled")
        {
            if (slot != null && !IsPast(a.Date, a.Time)) slot.Available = true;
            var reasonText = string.IsNullOrWhiteSpace(dto.Reason) ? "Клиент не явился / отменено" : dto.Reason;
            c.Items["LogNote"] = "Причина отмены: " + reasonText;
            c.Items["Action"] = $"Запись на {FmtDate(a.Date)} в {a.Time} переведена в статус «Отменена» ({reasonText})";
        }
        else if (dto.Status == "Completed")
        {
            if (slot != null) slot.Available = false;
            c.Items["LogNote"] = "Приём завершён";
            c.Items["Action"] = $"Приём {FmtDate(a.Date)} в {a.Time} отмечен как «Завершён»";
        }
        else if (dto.Status == "Active")
        {
            if (slot != null) slot.Available = false;
            c.Items["Action"] = $"Запись на {FmtDate(a.Date)} в {a.Time} возвращена в статус «Активна»";
        }

        db.SaveChanges();
        return Success(a, "Статус записи обновлён");
    }

    if (a.Status != "Active") return Fail(400, "Переносить можно только активные записи");

    var docId = dto.DoctorId ?? a.DoctorId;
    var date = dto.Date ?? a.Date;
    var time = dto.Time ?? a.Time;

    if (docId != a.DoctorId || date != a.Date || time != a.Time)
    {
        if (string.IsNullOrWhiteSpace(dto.Reason)) return Fail(400, "Укажите причину переноса");
        if (!ValidDate(date) || !ValidTime(time)) return Fail(400, "Неверный формат даты или времени");
        if (IsPast(date, time)) return Fail(400, "Нельзя перенести на прошедшее время");
        if (!db.Users.Any(d => d.Id == docId && d.Role == "Doctor" && !d.IsBlocked)) return Fail(404, "Врач не найден");

        EnsureDoctorDateSlots(db, docId, date);
        c.Items["LogNote"] = "Причина переноса: " + dto.Reason;
        var slot = db.ScheduleSlots.FirstOrDefault(s => s.DoctorId == docId && s.Date == date && s.Time == time);
        var busy = db.Appointments.Any(x => x.DoctorId == docId && x.Date == date && x.Time == time && x.Status == "Active" && x.Id != id);
        if (slot is null || !slot.Available || busy) return Fail(409, "Новое время занято или вне графика");

        var old = db.ScheduleSlots.FirstOrDefault(s => s.DoctorId == a.DoctorId && s.Date == a.Date && s.Time == a.Time);
        if (old != null) old.Available = true;
        slot.Available = false;
        a.DoctorId = docId; a.Date = date; a.Time = time;
    }
    if (dto.Complaints != null) a.Complaints = dto.Complaints;
    db.SaveChanges();
    c.Items["Action"] = $"Запись перенесена на {FmtDate(a.Date)} в {a.Time} (врач {DocName(db, a.DoctorId)})";
    return Success(a, "Запись перенесена");
});

app.MapDelete("/api/appointments/{id:int}", (int id, string? reason, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    var a = db.Appointments.Find(id);
    if (a is null) return Fail(404, "Запись не найдена");
    var p = db.Patients.Find(a.PatientId);
    if (p is null || !CanSee(db, u, p)) return Fail(403, "Нет доступа");
    if (u.Role == "Client" && IsPast(a.Date, a.Time))
        return Fail(400, "Время приёма уже вышло — статус выставляется сотрудником клиники");
    if (a.Status != "Active") return Fail(400, "Запись уже неактивна");

    a.Status = "Cancelled";
    c.Items["Action"] = $"Отменена запись питомца «{p.Name}» на {FmtDate(a.Date)} в {a.Time}" + (string.IsNullOrWhiteSpace(reason) ? "" : $" (причина: {reason})");
    c.Items["LogNote"] = "Причина отмены: " + (string.IsNullOrWhiteSpace(reason) ? "не указана" : reason);
    var slot = db.ScheduleSlots.FirstOrDefault(s => s.DoctorId == a.DoctorId && s.Date == a.Date && s.Time == a.Time);
    if (slot != null && !IsPast(a.Date, a.Time)) slot.Available = true;
    db.SaveChanges();
    return Success(new { a.Id, reason }, "Запись отменена");
});

// Медкарты и стоимость услуг (чеки)
app.MapGet("/api/medical-records/{patientId:int}", (int patientId, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    var p = db.Patients.Find(patientId);
    if (p is null) return Fail(404, "Пациент не найден");
    if (!CanSee(db, u, p)) return Fail(403, "Это не ваш питомец");

    var bills = db.Database.SqlQueryRaw<BillingRow>("SELECT RecordId, Services, TotalCost FROM RecordBilling").ToDictionary(b => b.RecordId);
    var recs = db.MedicalRecords.Where(r => r.PatientId == patientId).OrderByDescending(r => r.VisitDate).ToList()
        .Select(r =>
        {
            bills.TryGetValue(r.Id, out var bill);
            return new
            {
                r.Id,
                r.PatientId,
                r.DoctorId,
                r.VisitDate,
                r.Complaints,
                r.Diagnosis,
                r.Treatment,
                r.Recommendations,
                doctorName = db.Users.Where(d => d.Id == r.DoctorId).Select(d => string.IsNullOrEmpty(d.FullName) ? d.Login : d.FullName).FirstOrDefault(),
                services = bill?.Services ?? "",
                totalCost = bill?.TotalCost ?? 0
            };
        }).ToList();
    return Success(new { patient = p, history = recs });
});

app.MapPost("/api/medical-records", (MedicalRecordCreateExtendedDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u, "Doctor", "Admin"); if (deny != null) return deny;
    var recPatient = db.Patients.Find(dto.PatientId);
    if (recPatient is null) return Fail(404, "Пациент не найден");
    if (string.IsNullOrWhiteSpace(dto.Diagnosis)) return Fail(400, "Диагноз обязателен");
    var doctorId = u.Role == "Doctor" ? u.Id : dto.DoctorId;
    if (!db.Users.Any(d => d.Id == doctorId && d.Role == "Doctor")) return Fail(400, "Укажите врача");

    var rec = new MedicalRecord
    {
        PatientId = dto.PatientId,
        DoctorId = doctorId,
        VisitDate = DateTime.UtcNow,
        Complaints = dto.Complaints ?? "",
        Diagnosis = dto.Diagnosis,
        Treatment = dto.Treatment ?? "",
        Recommendations = dto.Recommendations ?? ""
    };
    db.MedicalRecords.Add(rec);
    db.SaveChanges();

    db.Database.ExecuteSqlRaw(
        "INSERT OR REPLACE INTO RecordBilling (RecordId, Services, TotalCost) VALUES ({0}, {1}, {2})",
        rec.Id, dto.Services ?? "", dto.TotalCost ?? 0);

    c.Items["Action"] = $"Внесён диагноз питомцу «{recPatient.Name}»: {rec.Diagnosis}";
    return Success(rec, "Осмотр и счёт сохранены");
});

app.MapPatch("/api/medical-records/{id:int}", (int id, MedicalRecordPatchDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u, "Doctor", "Admin"); if (deny != null) return deny;
    var r = db.MedicalRecords.Find(id);
    if (r is null) return Fail(404, "Запись не найдена");
    if (u.Role == "Doctor" && r.DoctorId != u.Id) return Fail(403, "Редактировать можно только свои записи");
    if (dto.Complaints != null) r.Complaints = dto.Complaints;
    if (!string.IsNullOrWhiteSpace(dto.Diagnosis)) r.Diagnosis = dto.Diagnosis;
    if (dto.Treatment != null) r.Treatment = dto.Treatment;
    if (dto.Recommendations != null) r.Recommendations = dto.Recommendations;
    db.SaveChanges();
    c.Items["Action"] = $"Изменена запись медкарты питомца «{db.Patients.Where(x => x.Id == r.PatientId).Select(x => x.Name).FirstOrDefault()}»";
    return Success(r, "Запись обновлена");
});

// Статистика и аналитика для дашборда
app.MapGet("/api/stats", (AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _); if (deny != null) return deny;
    AutoCompletePastAppointments(db);

    var species = db.Patients
        .GroupBy(p => p.Species)
        .Select(g => new { name = g.Key, count = g.Count() })
        .OrderByDescending(x => x.count).ToList();

    var appts = new
    {
        active = db.Appointments.Count(a => a.Status == "Active"),
        completed = db.Appointments.Count(a => a.Status == "Completed"),
        cancelled = db.Appointments.Count(a => a.Status == "Cancelled")
    };

    var bills = db.Database.SqlQueryRaw<BillingRow>("SELECT RecordId, Services, TotalCost FROM RecordBilling").ToList();
    var totalRevenue = bills.Sum(b => b.TotalCost);

    var doctors = db.Users.Where(d => d.Role == "Doctor" && !d.IsBlocked).ToList()
        .Select(d => new
        {
            name = string.IsNullOrEmpty(d.FullName) ? d.Login : d.FullName,
            appointments = db.Appointments.Count(a => a.DoctorId == d.Id && a.Status != "Cancelled"),
            records = db.MedicalRecords.Count(r => r.DoctorId == d.Id)
        }).ToList();

    return Success(new { species, appts, doctors, totalRevenue, totalPatients = db.Patients.Count() });
});

// Расписание
app.MapGet("/api/schedule/template/{doctorId:int}", (int doctorId, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _); if (deny != null) return deny;
    return Success(new { doctorId, hours = GetDoctorTemplate(db, doctorId) });
});

app.MapPut("/api/schedule/template", (DoctorTemplateDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _, "Admin"); if (deny != null) return deny;
    if (!db.Users.Any(d => d.Id == dto.DoctorId && d.Role == "Doctor")) return Fail(404, "Врач не найден");

    var times = (dto.Hours ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(ValidTime).Distinct().OrderBy(x => x).ToList();
    if (times.Count == 0) return Fail(400, "Укажите хотя бы одно время (чч:мм)");
    var cleanHours = string.Join(",", times);

    db.Database.ExecuteSqlRaw(
        "INSERT INTO DoctorDefaultHours (DoctorId, Hours) VALUES ({0}, {1}) ON CONFLICT(DoctorId) DO UPDATE SET Hours = {1}",
        dto.DoctorId, cleanHours);

    var today = DateTime.Now.Date.ToString("yyyy-MM-dd");
    var futureFree = db.ScheduleSlots
        .Where(s => s.DoctorId == dto.DoctorId && s.Available && string.Compare(s.Date, today) >= 0)
        .ToList().Where(s => !IsPast(s.Date, s.Time)).ToList();

    db.ScheduleSlots.RemoveRange(futureFree);
    db.SaveChanges();
    db.Database.ExecuteSqlRaw("DELETE FROM ScheduleDaysInit WHERE DoctorId = {0} AND Date >= {1}", dto.DoctorId, today);
    EnsureUpcomingScheduleForAllDoctors(db, dto.DoctorId);
    return Success(new { dto.DoctorId, hours = cleanHours }, "Стабильное расписание врача обновлено");
});

app.MapGet("/api/schedule", (int? doctorId, string? date, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _); if (deny != null) return deny;
    AutoCompletePastAppointments(db);
    EnsureUpcomingScheduleForAllDoctors(db, doctorId, date);

    var q = db.ScheduleSlots.AsQueryable();
    if (doctorId.HasValue) q = q.Where(s => s.DoctorId == doctorId);
    if (!string.IsNullOrWhiteSpace(date)) q = q.Where(s => s.Date == date);

    var list = q.OrderBy(s => s.Date).ThenBy(s => s.Time).ToList()
        .Select(s =>
        {
            var past = IsPast(s.Date, s.Time);
            return new { s.Id, s.DoctorId, s.Date, s.Time, s.Available, isPast = past, status = past ? "Completed" : (s.Available ? "Free" : "Busy") };
        }).ToList();
    return Success(list);
});

app.MapPost("/api/schedule", (ScheduleSlot dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _, "Admin"); if (deny != null) return deny;
    if (!db.Users.Any(d => d.Id == dto.DoctorId && d.Role == "Doctor")) return Fail(404, "Врач не найден");
    if (!ValidDate(dto.Date) || !ValidTime(dto.Time)) return Fail(400, "Дата и время обязательны");
    if (IsPast(dto.Date, dto.Time)) return Fail(400, "Нельзя добавить слот на прошедшее время");
    EnsureDoctorDateSlots(db, dto.DoctorId, dto.Date);
    if (db.ScheduleSlots.Any(s => s.DoctorId == dto.DoctorId && s.Date == dto.Date && s.Time == dto.Time))
        return Fail(409, "Такой слот уже существует");
    dto.Id = 0; dto.Available = true;
    db.ScheduleSlots.Add(dto);
    db.SaveChanges();
    return Success(dto, "Слот добавлен");
});

app.MapPatch("/api/schedule/{id:int}", (int id, ScheduleSlot dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _, "Admin"); if (deny != null) return deny;
    var s = db.ScheduleSlots.Find(id);
    if (s is null) return Fail(404, "Слот не найден");
    if (IsPast(s.Date, s.Time)) return Fail(400, "Слот уже завершён");
    if (!s.Available) return Fail(409, "На этот слот есть запись");
    var nd = string.IsNullOrWhiteSpace(dto.Date) ? s.Date : dto.Date;
    var nt = string.IsNullOrWhiteSpace(dto.Time) ? s.Time : dto.Time;
    if (!ValidDate(nd) || !ValidTime(nt)) return Fail(400, "Неверный формат даты или времени");
    if (IsPast(nd, nt)) return Fail(400, "Нельзя перенести слот на прошедшее время");
    if (db.ScheduleSlots.Any(x => x.Id != id && x.DoctorId == s.DoctorId && x.Date == nd && x.Time == nt))
        return Fail(409, "Такой слот уже существует");
    s.Date = nd; s.Time = nt;
    db.SaveChanges();
    return Success(s, "Слот изменён");
});

app.MapDelete("/api/schedule/{id:int}", (int id, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out _, "Admin"); if (deny != null) return deny;
    var s = db.ScheduleSlots.Find(id);
    if (s is null) return Fail(404, "Слот не найден");
    if (!s.Available && !IsPast(s.Date, s.Time)) return Fail(409, "На этот слот есть активная запись");
    db.ScheduleSlots.Remove(s);
    db.SaveChanges();
    return Success(null, "Слот удалён");
});

// Профиль и история
app.MapGet("/api/profile", (AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    var o = db.Owners.FirstOrDefault(x => x.UserId == u.Id);
    return Success(new
    {
        u.Login,
        u.Role,
        fullName = o != null && o.FullName != u.Login && Filled(o.FullName) ? o.FullName : "",
        phone = Filled(o?.Phone) ? o!.Phone : "",
        email = Filled(o?.Email) ? o!.Email : "",
        address = Filled(o?.Address) ? o!.Address : "",
        complete = u.Role != "Client" || ProfileComplete(o, u)
    });
});

app.MapPatch("/api/profile", (ProfileDto dto, AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u, "Client"); if (deny != null) return deny;
    if (!Filled(dto.FullName) || !Filled(dto.Phone) || !Filled(dto.Email) || !Filled(dto.Address))
        return Fail(400, "Заполните ФИО, телефон, email и адрес");
    if (dto.Phone!.Count(char.IsDigit) < 10) return Fail(400, "Телефон должен содержать не менее 10 цифр");
    if (!dto.Email!.Contains('@') || !dto.Email.Contains('.')) return Fail(400, "Некорректный email");

    var o = db.Owners.FirstOrDefault(x => x.UserId == u.Id);
    if (o is null) { o = new Owner { UserId = u.Id }; db.Owners.Add(o); }
    o.FullName = dto.FullName!.Trim(); o.Phone = dto.Phone!.Trim();
    o.Email = dto.Email!.Trim(); o.Address = dto.Address!.Trim();
    db.SaveChanges();
    c.Items["Action"] = "Обновлены персональные данные";
    return Success(new { complete = true }, "Персональные данные сохранены");
});

app.MapGet("/api/history", (AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    if (u.Role != "Admin")
    {
        var mine = db.History.Where(h => h.UserId == u.Id && h.Endpoint.Contains(ActionSep))
            .OrderByDescending(h => h.Timestamp).Take(300).ToList()
            .Select(h => new { h.Id, h.Timestamp, action = h.Endpoint.Substring(h.Endpoint.IndexOf(ActionSep) + ActionSep.Length) })
            .ToList();
        return Success(mine);
    }
    return Success(db.History.OrderByDescending(h => h.Timestamp).Take(300).Select(h => new
    {
        h.Id,
        h.UserId,
        h.Method,
        h.Endpoint,
        h.Timestamp,
        login = db.Users.Where(x => x.Id == h.UserId).Select(x => x.Login).FirstOrDefault()
    }).ToList());
});

app.MapDelete("/api/history", (AppDbContext db, HttpContext c) =>
{
    var deny = Check(c, db, out var u); if (deny != null) return deny;
    db.History.RemoveRange(db.History.Where(h => h.UserId == u.Id));
    db.SaveChanges();
    return Success(null, "История удалена");
});

app.Run();
static string DocName(AppDbContext db, int id) =>
    db.Users.Where(d => d.Id == id).Select(d => string.IsNullOrEmpty(d.FullName) ? d.Login : d.FullName).FirstOrDefault() ?? "—";
static bool Filled(string? s) => !string.IsNullOrWhiteSpace(s) && s.Trim() != "—";
static bool ProfileComplete(Owner? o, User u) =>
    o != null && Filled(o.FullName) && o.FullName != u.Login && Filled(o.Phone) && Filled(o.Email) && Filled(o.Address);
static string FmtDate(string d) =>
    DateTime.TryParseExact(d, "yyyy-MM-dd", null, DateTimeStyles.None, out var x) ? x.ToString("dd.MM.yyyy") : d;

partial class Program
{
    public const string ActionSep = " #| ";
    public const string DefaultDailyHours = "09:00,10:00,11:00,12:00,14:00,15:00,16:00,17:00";
    public const string SmtpHost = "smtp.gmail.com";
    public const int SmtpPort = 587;
    public const string SmtpUser = "";
    public const string SmtpPass = "";
    public static string JwtSecret { get; set; } = "";
    public const int JwtLifetimeHours = 24;
}

public record ResetCodeRow(string Login, string Code, string ExpiresAt);
public record VaccinationRow(int Id, int PatientId, string VaccineName, string DateGiven, string NextDueDate, string Notes);
public record BillingRow(int RecordId, string Services, double TotalCost);
record RegisterExtendedDto(string? Login, string? Password, string? Email);
record ForgotRequestDto(string? Login, string? Email);
record ForgotConfirmDto(string? Login, string? Code, string? NewPassword);
record VaccinationDto(int PatientId, string? VaccineName, string? DateGiven, string? NextDueDate, string? Notes);
record MedicalRecordCreateExtendedDto(int PatientId, int DoctorId, string? Complaints, string? Diagnosis, string? Treatment, string? Recommendations, string? Services, double? TotalCost);
record DoctorTemplateDto(int DoctorId, string? Hours);
record ProfileDto(string? FullName, string? Phone, string? Email, string? Address);
record ChangePasswordDto(string? OldPassword, string? NewPassword);
record UpdateUserDto(string? Login, string? Password, string? Role, bool? IsBlocked, string? FullName);
record PatientDto(string? Name, string? Species, string? Breed, int? Age, double? Weight, string? Notes, string? Photo,
    int? OwnerId, string? OwnerFullName, string? OwnerPhone, string? OwnerEmail, string? OwnerAddress);
record AppointmentPatchDto(int? DoctorId, string? Date, string? Time, string? Complaints, string? Status, string? Reason);
record MedicalRecordPatchDto(string? Complaints, string? Diagnosis, string? Treatment, string? Recommendations);
record CreateUserDto(string? Login, string? Password, string? Role, string? FullName);
record SeedAdminConfig(string Login, string Password, string? FullName);