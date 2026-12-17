using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);
var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShopManager");
Directory.CreateDirectory(root);
var dbPath = Path.Combine(root, "shopmanager.sqlite3");
var tokenPath = Path.Combine(root, "pairing_token.txt");
var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, ForeignKeys = true }.ToString();
builder.Services.AddHostedService(_ => new BackupWorker(cs, root));
await Store.Initialize(cs);
await PairToken.Get(tokenPath); // Create the pairing token before serving, matching the Python master.
var app = builder.Build();
app.Use(async (context,next) =>
{
    context.Response.Headers["Cache-Control"] = "no-store";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    await next();
});

app.MapGet("/health", () => Results.Json(new { service = "ShopManager", implementation = "dotnet", role = "master", database_authority = "master", pairing_required = true }));
app.MapPost("/pair", async (PairRequest request) =>
{
    var expected = await PairToken.Get(tokenPath);
    if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.PairingCode ?? ""), Encoding.UTF8.GetBytes(expected)))
        return Results.Json(new { error = "کد جفت‌سازی صحیح نیست" }, statusCode: 401);
    var id = Guid.NewGuid().ToString("N");
    var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(36)).TrimEnd('=').Replace('+','-').Replace('/','_');
    await using var db = new SqliteConnection(cs); await db.OpenAsync();
    await using var tx = db.BeginTransaction();
    await using var cmd = db.CreateCommand(); cmd.Transaction=tx;
    cmd.CommandText = "INSERT INTO paired_devices(id,name,token_hash,created_at) VALUES($id,$name,$hash,$now)";
    cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$name", Clean(request.DeviceName,80));
    cmd.Parameters.AddWithValue("$hash", Hash(token)); cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
    await cmd.ExecuteNonQueryAsync();
    await using(var audit=db.CreateCommand()){audit.Transaction=tx;audit.CommandText="INSERT INTO sync_audit(device_id,action,created_at) VALUES($id,'paired',$now)";audit.Parameters.AddWithValue("$id",id);audit.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await audit.ExecuteNonQueryAsync();}
    await tx.CommitAsync();
    return Results.Json(new { device_id = id, device_token = token, device_name = Clean(request.DeviceName,80) });
});
app.MapGet("/snapshot", async (HttpContext ctx) =>
{
    var device = await Auth(ctx, cs);
    if (device is null) return Denied();
    return Results.Json(await Store.Snapshot(cs));
});
app.MapGet("/backups", async (HttpContext ctx) =>
{
    var device = await Auth(ctx, cs);
    if (device is null) return Denied();
    return Results.Json(new { backups = Store.ListBackups(root) });
});
app.MapPost("/backups", async (HttpContext ctx) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    try { return Results.Json(await Store.CreateBackup(cs, root)); }
    catch (Exception ex) { return Results.Json(new { error = "ساخت نسخه پشتیبان ناموفق بود", detail = ex.Message }, statusCode: 500); }
});
app.MapGet("/local/settings", async (HttpContext ctx) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    return Results.Json(await Store.Settings(cs));
});
app.MapPost("/local/password/verify", async (HttpContext ctx, JsonElement body) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    var password=body.TryGetProperty("password",out var value)?value.GetString()??"": "";
    return Results.Json(new { valid=await Store.VerifyPassword(cs,password) });
});
app.MapPost("/local/password/set", async (HttpContext ctx, JsonElement body) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    var password=body.TryGetProperty("password",out var value)?value.GetString()??"": "";
    if(password.Length<6)return Results.Json(new {ok=false,error="رمز برنامه باید حداقل ۶ کاراکتر باشد."},statusCode:400);
    await Store.SetPassword(cs,password);
    return Results.Json(new {ok=true});
});
app.MapGet("/local/snapshot", async (HttpContext ctx) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    return Results.Json(await Store.Snapshot(cs));
});
app.MapGet("/local/backups", async (HttpContext ctx) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    return Results.Json(new { backups = Store.ListBackups(root) });
});
app.MapGet("/local/devices", async (HttpContext ctx) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    return Results.Json(new { devices = await Store.ListDevices(cs) });
});
app.MapPost("/local/backups/{filename}/restore", async (HttpContext ctx, string filename) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    try { return Results.Json(await Store.RestoreBackup(cs,root,filename)); }
    catch (FileNotFoundException ex) { return Results.Json(new { error=ex.Message },statusCode:404); }
    catch (ArgumentException ex) { return Results.Json(new { error=ex.Message },statusCode:400); }
    catch (Exception ex) { return Results.Json(new { error="بازیابی نسخه پشتیبان ناموفق بود",detail=ex.Message },statusCode:500); }
});
app.MapPost("/local/devices/{id}/revoke", async (HttpContext ctx, string id) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    try { await Store.RevokeDevice(cs,id); return Results.Json(new { ok=true }); }
    catch (ArgumentException ex) { return Results.Json(new { ok=false,error=ex.Message },statusCode:404); }
});
app.MapPost("/local/operation", async (HttpContext ctx, JsonElement operation) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Denied();
    try { return Results.Json(new { ok = true, result = await Store.Apply(cs, operation, "local-master") }); }
    catch (ArgumentException ex) { return Results.Json(new { ok = false, error = ex.Message }, statusCode: 400); }
});
app.MapPost("/operation", async (HttpContext ctx, JsonElement operation) =>
{
    var device = await Auth(ctx, cs);
    if (device is null) return Denied();
    try { return Results.Json(new { ok = true, result = await Store.Apply(cs, operation, device.Id) }); }
    catch (ArgumentException ex) { return Results.Json(new { ok = false, error = ex.Message }, statusCode: 400); }
});
app.Run("http://0.0.0.0:8765");

static IResult Denied() => Results.Json(new { error = "دستگاه جفت‌سازی نشده یا دسترسی آن لغو شده است" }, statusCode: 401);
static string Clean(string? s, int max) { var v = (s ?? "").Trim(); return v.Length > max ? v[..max] : v; }
static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
static async Task<Device?> Auth(HttpContext ctx, string cs)
{
    var token = ctx.Request.Headers["X-ShopManager-Token"].ToString();
    if (string.IsNullOrWhiteSpace(token)) return null;
    await using var db = new SqliteConnection(cs); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT id,name FROM paired_devices WHERE token_hash=$hash AND revoked=0";
    cmd.Parameters.AddWithValue("$hash", Hash(token));
    string? id=null; string? name=null;
    await using (var rd = await cmd.ExecuteReaderAsync()) { if (!await rd.ReadAsync()) return null; id=rd.GetString(0); name=rd.GetString(1); }
    await using(var seen=db.CreateCommand()){seen.CommandText="UPDATE paired_devices SET last_seen_at=$now WHERE id=$id";seen.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));seen.Parameters.AddWithValue("$id",id);await seen.ExecuteNonQueryAsync();}
    return new Device(id!,name!);
}
record Device(string Id, string Name);
record PairRequest([property: JsonPropertyName("pairing_code")] string? PairingCode, [property: JsonPropertyName("device_name")] string? DeviceName);

static class PairToken
{
    public static async Task<string> Get(string path)
    {
        if (File.Exists(path)) return (await File.ReadAllTextAsync(path)).Trim();
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
        await File.WriteAllTextAsync(path, value);
        return value;
    }
}

static class Store
{
    public static async Task Initialize(string cs)
    {
        await using var db = new SqliteConnection(cs); await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS customers(id INTEGER PRIMARY KEY,name TEXT NOT NULL,first_name TEXT DEFAULT '',last_name TEXT DEFAULT '',phone TEXT DEFAULT '',address TEXT DEFAULT '',notes TEXT DEFAULT '',client_ref TEXT UNIQUE);
        CREATE TABLE IF NOT EXISTS items(id INTEGER PRIMARY KEY,sku TEXT UNIQUE,name TEXT NOT NULL,qty INTEGER NOT NULL DEFAULT 0 CHECK(qty>=0),cost INTEGER NOT NULL DEFAULT 0 CHECK(cost>=0),price INTEGER NOT NULL DEFAULT 0 CHECK(price>=0));
        CREATE TABLE IF NOT EXISTS jobs(id INTEGER PRIMARY KEY,order_code TEXT UNIQUE,client_ref TEXT UNIQUE,customer_id INTEGER NOT NULL REFERENCES customers(id),device TEXT NOT NULL DEFAULT '',problem TEXT DEFAULT '',intake_checks TEXT NOT NULL DEFAULT '[]',diagnosed_fault TEXT DEFAULT '',estimate_parts INTEGER NOT NULL DEFAULT 0,estimate_labor INTEGER NOT NULL DEFAULT 0,status TEXT NOT NULL DEFAULT 'در انتظار',labor INTEGER NOT NULL DEFAULT 0,discount INTEGER NOT NULL DEFAULT 0,paid INTEGER NOT NULL DEFAULT 0,created_at TEXT NOT NULL,notes TEXT DEFAULT '',power_state TEXT NOT NULL DEFAULT '',physical_condition TEXT NOT NULL DEFAULT '[]');
        CREATE TABLE IF NOT EXISTS job_items(id INTEGER PRIMARY KEY,job_id INTEGER NOT NULL REFERENCES jobs(id),item_id INTEGER NOT NULL REFERENCES items(id),qty INTEGER NOT NULL CHECK(qty>0),unit_price INTEGER NOT NULL,unit_cost INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS stock_log(id INTEGER PRIMARY KEY,item_id INTEGER NOT NULL REFERENCES items(id),change_qty INTEGER NOT NULL,reason TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS app_settings(key TEXT PRIMARY KEY,value TEXT NOT NULL DEFAULT '');
        CREATE TABLE IF NOT EXISTS paired_devices(id TEXT PRIMARY KEY,name TEXT NOT NULL,token_hash TEXT NOT NULL UNIQUE,created_at TEXT NOT NULL,last_seen_at TEXT,revoked INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS sync_operations(operation_id TEXT PRIMARY KEY,device_id TEXT NOT NULL,kind TEXT NOT NULL,result_json TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS sync_audit(id INTEGER PRIMARY KEY,device_id TEXT NOT NULL,action TEXT NOT NULL,operation_id TEXT,created_at TEXT NOT NULL);
        """;
        await cmd.ExecuteNonQueryAsync();
        await AddColumn(db,"customers","first_name","TEXT DEFAULT ''");
        await AddColumn(db,"customers","last_name","TEXT DEFAULT ''");
        await AddColumn(db,"customers","client_ref","TEXT");
        foreach (var col in new[] { ("client_ref","TEXT"),("order_code","TEXT"),("intake_checks","TEXT NOT NULL DEFAULT '[]'"),("diagnosed_fault","TEXT DEFAULT ''"),("estimate_parts","INTEGER NOT NULL DEFAULT 0"),("estimate_labor","INTEGER NOT NULL DEFAULT 0"),("power_state","TEXT NOT NULL DEFAULT ''"),("physical_condition","TEXT NOT NULL DEFAULT '[]'") })
            await AddColumn(db,"jobs",col.Item1,col.Item2);

        var legacyCustomers=new List<(long id,string name,string first)>();
        await using(var q=db.CreateCommand()){
            q.CommandText="SELECT id,name,first_name FROM customers WHERE COALESCE(last_name,'')=''";
            await using var rd=await q.ExecuteReaderAsync();
            while(await rd.ReadAsync())legacyCustomers.Add((rd.GetInt64(0),rd.IsDBNull(1)?"":rd.GetString(1),rd.IsDBNull(2)?"":rd.GetString(2)));
        }
        foreach(var customer in legacyCustomers){
            if(customer.first.Length==0||customer.first==customer.name){
                var parts=customer.name.Trim().Split(' ',2,StringSplitOptions.RemoveEmptyEntries);
                var first=parts.Length>0?parts[0]:"";var last=parts.Length>1?parts[1]:"";
                await using var update=db.CreateCommand();update.CommandText="UPDATE customers SET first_name=$first,last_name=$last WHERE id=$id";
                update.Parameters.AddWithValue("$first",first);update.Parameters.AddWithValue("$last",last);update.Parameters.AddWithValue("$id",customer.id);await update.ExecuteNonQueryAsync();
            }
        }
        await using(var sku=db.CreateCommand()){sku.CommandText="UPDATE items SET sku='ITM-' || printf('%06d',id) WHERE sku IS NULL OR sku=''";await sku.ExecuteNonQueryAsync();}
        var legacyJobs=new List<(long id,string created)>();
        await using(var q=db.CreateCommand()){
            q.CommandText="SELECT id,created_at FROM jobs WHERE order_code IS NULL OR order_code=''";
            await using var rd=await q.ExecuteReaderAsync();
            while(await rd.ReadAsync())legacyJobs.Add((rd.GetInt64(0),rd.IsDBNull(1)?"":rd.GetString(1)));
        }
        foreach(var job in legacyJobs){
            var year=job.created.Length>=4&&job.created[..4].All(char.IsDigit)?job.created[..4]:"0000";
            await using var update=db.CreateCommand();update.CommandText="UPDATE jobs SET order_code=$code WHERE id=$id";
            update.Parameters.AddWithValue("$code",$"SM-{year}-{job.id:000000}");update.Parameters.AddWithValue("$id",job.id);await update.ExecuteNonQueryAsync();
        }
        await using(var index=db.CreateCommand()){index.CommandText="CREATE UNIQUE INDEX IF NOT EXISTS idx_jobs_order_code ON jobs(order_code)";await index.ExecuteNonQueryAsync();}
    }
    static async Task AddColumn(SqliteConnection db,string table,string column,string definition)
    {
        await using var q=db.CreateCommand(); q.CommandText=$"PRAGMA table_info({table})";
        await using var rd=await q.ExecuteReaderAsync();
        while(await rd.ReadAsync()) if(rd.GetString(1)==column) return;
        await rd.DisposeAsync();
        await using var alter=db.CreateCommand(); alter.CommandText=$"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        await alter.ExecuteNonQueryAsync();
    }
    public static async Task<object> Settings(string cs)
    {
        await using var db=new SqliteConnection(cs);await db.OpenAsync();
        var values=new Dictionary<string,string>();
        await using var cmd=db.CreateCommand();cmd.CommandText="SELECT key,value FROM app_settings";
        await using var rd=await cmd.ExecuteReaderAsync();while(await rd.ReadAsync())values[rd.GetString(0)]=rd.GetString(1);
        return values;
    }
    public static async Task SetSetting(string cs,string key,string value)
    {
        await using var db=new SqliteConnection(cs);await db.OpenAsync();await using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT INTO app_settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        cmd.Parameters.AddWithValue("$key",key);cmd.Parameters.AddWithValue("$value",value);await cmd.ExecuteNonQueryAsync();
    }
    public static async Task SetPassword(string cs,string password)
    {
        var salt=Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var digest=Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password),Encoding.UTF8.GetBytes(salt),240000,HashAlgorithmName.SHA256,32)).ToLowerInvariant();
        await SetSetting(cs,"password_hash",salt+"$"+digest);
    }
    public static async Task<bool> VerifyPassword(string cs,string password)
    {
        await using var db=new SqliteConnection(cs);await db.OpenAsync();await using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT value FROM app_settings WHERE key='password_hash'";
        var stored=Convert.ToString(await cmd.ExecuteScalarAsync())??"";
        var parts=stored.Split('
        await using var db=new SqliteConnection(cs);await db.OpenAsync();
        var rows=new List<object>();await using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT id,name,created_at,last_seen_at,revoked FROM paired_devices ORDER BY created_at DESC";
        await using var rd=await cmd.ExecuteReaderAsync();
        while(await rd.ReadAsync())rows.Add(new {id=rd.GetString(0),name=rd.GetString(1),created_at=rd.GetString(2),last_seen_at=rd.IsDBNull(3)?null:rd.GetString(3),revoked=rd.GetInt32(4)});
        return rows;
    }
    public static async Task RevokeDevice(string cs,string id)
    {
        await using var db=new SqliteConnection(cs);await db.OpenAsync();await using var tx=db.BeginTransaction();
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="UPDATE paired_devices SET revoked=1 WHERE id=$id";cmd.Parameters.AddWithValue("$id",id);
        if(await cmd.ExecuteNonQueryAsync()==0)throw new ArgumentException("دستگاه پیدا نشد");
        await using(var audit=db.CreateCommand()){audit.Transaction=tx;audit.CommandText="INSERT INTO sync_audit(device_id,action,created_at) VALUES($id,'revoked',$now)";audit.Parameters.AddWithValue("$id",id);audit.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await audit.ExecuteNonQueryAsync();}
        await tx.CommitAsync();
    }
    public static object ListBackups(string root)
    {
        var dir=Path.Combine(root,"backups");Directory.CreateDirectory(dir);
        return Directory.GetFiles(dir,"shopmanager-master-*.sqlite3").Select(path=>new FileInfo(path))
            .OrderByDescending(file=>file.LastWriteTimeUtc)
            .Select(file=>new {filename=file.Name,size_bytes=file.Length,modified_at=file.LastWriteTime.ToString("yyyy-MM-ddTHH:mm:ss")}).ToList();
    }
    public static async Task<object> RestoreBackup(string cs,string root,string filename)
    {
        var name=Clip(filename,180);
        if(name!=Path.GetFileName(name)||!name.StartsWith("shopmanager-master-",StringComparison.Ordinal)||!name.EndsWith(".sqlite3",StringComparison.Ordinal))
            throw new ArgumentException("نام فایل پشتیبان معتبر نیست");
        var dir=Path.GetFullPath(Path.Combine(root,"backups"));
        var sourcePath=Path.GetFullPath(Path.Combine(dir,name));
        if(!string.Equals(Path.GetDirectoryName(sourcePath),dir,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("مسیر فایل پشتیبان معتبر نیست");
        if(!File.Exists(sourcePath))throw new FileNotFoundException("نسخه پشتیبان انتخاب‌شده پیدا نشد");
        var readOnlyCs=new SqliteConnectionStringBuilder{DataSource=sourcePath,Mode=SqliteOpenMode.ReadOnly}.ToString();
        await using(var verify=new SqliteConnection(readOnlyCs)){
            await verify.OpenAsync();
            await using var integrity=verify.CreateCommand();integrity.CommandText="PRAGMA integrity_check";
            if(Convert.ToString(await integrity.ExecuteScalarAsync())!="ok")throw new ArgumentException("فایل پشتیبان سالم نیست");
            await using var tables=verify.CreateCommand();tables.CommandText="SELECT name FROM sqlite_master WHERE type='table'";
            var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using(var rd=await tables.ExecuteReaderAsync())while(await rd.ReadAsync())found.Add(rd.GetString(0));
            var required=new[]{"customers","items","jobs","job_items","stock_log","app_settings","paired_devices","sync_operations","sync_audit"};
            if(required.Any(table=>!found.Contains(table)))throw new ArgumentException("فایل انتخاب‌شده متعلق به پایگاه داده کامل ShopManager نیست");
        }
        await CreateBackup(cs,root);
        var safety=Directory.GetFiles(dir,"shopmanager-master-*.sqlite3").Select(path=>new FileInfo(path)).OrderByDescending(file=>file.LastWriteTimeUtc).First().Name;
        await using(var source=new SqliteConnection(readOnlyCs)){
            await source.OpenAsync();
            await using(var target=new SqliteConnection(cs)){
                await target.OpenAsync();source.BackupDatabase(target);
                await using var check=target.CreateCommand();check.CommandText="PRAGMA integrity_check";
                if(Convert.ToString(await check.ExecuteScalarAsync())!="ok")throw new InvalidOperationException("بررسی سلامت پایگاه داده پس از بازیابی ناموفق بود");
            }
        }
        await Initialize(cs);
        return new {restored=name,safety_backup=safety,integrity="ok"};
    }
    public static async Task<object> CreateBackup(string cs,string root)
    {
        var dir=Path.Combine(root,"backups");Directory.CreateDirectory(dir);
        var stamp=DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff");
        var destination=Path.Combine(dir,$"shopmanager-master-{stamp}.sqlite3");
        try {
            await using var source=new SqliteConnection(cs);await source.OpenAsync();
            var targetCs=new SqliteConnectionStringBuilder{DataSource=destination}.ToString();
            await using var target=new SqliteConnection(targetCs);await target.OpenAsync();
            source.BackupDatabase(target);
            await using var check=target.CreateCommand();check.CommandText="PRAGMA integrity_check";
            var integrity=Convert.ToString(await check.ExecuteScalarAsync());
            if(integrity!="ok")throw new InvalidOperationException("بررسی سلامت نسخه پشتیبان ناموفق بود");
            var files=Directory.GetFiles(dir,"shopmanager-master-*.sqlite3").Select(path=>new FileInfo(path)).OrderByDescending(file=>file.LastWriteTimeUtc).ToList();
            foreach(var old in files.Skip(30))old.Delete();
            var info=new FileInfo(destination);
            return new {filename=info.Name,size_bytes=info.Length,integrity="ok",retained=Math.Min(files.Count,30)};
        } catch { if(File.Exists(destination))File.Delete(destination);throw; }
    }
    public static async Task<object> Snapshot(string cs)
    {
        await using var db=new SqliteConnection(cs); await db.OpenAsync();
        return new { role="master", database_authority="master",
            customers=await Rows(db,"SELECT id,name,first_name,last_name,phone,address,notes,client_ref FROM customers ORDER BY id DESC"),
            items=await Rows(db,"SELECT id,sku,name,qty,cost,price FROM items ORDER BY id DESC"),
            jobs=await Rows(db,"SELECT j.*,c.name AS customer_name,c.first_name,c.last_name,c.phone,c.address FROM jobs j JOIN customers c ON c.id=j.customer_id ORDER BY j.id DESC"),
            stock_log=await Rows(db,"SELECT s.*,i.sku,i.name AS item_name FROM stock_log s JOIN items i ON i.id=s.item_id ORDER BY s.id DESC"),
            job_items=await Rows(db,"SELECT ji.*,i.sku,i.name AS item_name FROM job_items ji JOIN items i ON i.id=ji.item_id ORDER BY ji.id DESC"),
            server_time=DateTimeOffset.UtcNow };
    }
    static async Task<List<Dictionary<string,object?>>> Rows(SqliteConnection db,string sql)
    {
        var rows=new List<Dictionary<string,object?>>(); await using var cmd=db.CreateCommand();cmd.CommandText=sql;
        await using var rd=await cmd.ExecuteReaderAsync();
        while(await rd.ReadAsync()){var row=new Dictionary<string,object?>();for(int i=0;i<rd.FieldCount;i++)row[rd.GetName(i)]=rd.IsDBNull(i)?null:rd.GetValue(i);rows.Add(row);}
        return rows;
    }
    static string Clip(string? s, int max) { var v = (s ?? "").Trim(); return v.Length > max ? v[..max] : v; }
    static long LongValue(JsonElement obj,string key) => obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var v) && v.TryGetInt64(out var n) ? n : 0;
    static int IntValue(JsonElement obj,string key) => obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var v) && v.TryGetInt32(out var n) ? n : 0;
    static List<string> ReadTextArray(JsonElement obj,string key,int maxItems,int maxLength){
        if(!obj.TryGetProperty(key,out var v)||v.ValueKind!=JsonValueKind.Array)return new();
        if(v.GetArrayLength()>maxItems)throw new ArgumentException("فهرست ارسالی بیش از حد مجاز است");
        return v.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>Clip(x.GetString(),maxLength)).Where(x=>x.Length>0).Distinct().ToList();
    }
    public static async Task<object> Apply(string cs,JsonElement op,string device)
    {
        string Get(string key,string fallback="")=>op.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??fallback:fallback;
        if(op.ValueKind!=JsonValueKind.Object)throw new ArgumentException("اطلاعات درخواست معتبر نیست");
        var id=Get("operation_id",Get("ref"));var reference=Get("ref");var kind=Get("kind");
        if(id.Length<12||reference.Length<12)throw new ArgumentException("شناسه عملیات معتبر نیست");
        if(device!="local-master" && new[]{"job_intake","consume","job_save","customer_update","customer_delete","job_update","job_delete","settings_set"}.Contains(kind))
            throw new ArgumentException("این عملیات فقط از سیستم اصلی ویندوز قابل انجام است");
        await using var db=new SqliteConnection(cs);await db.OpenAsync();await using var tx=db.BeginTransaction();
        await using(var prior=db.CreateCommand()){prior.Transaction=tx;prior.CommandText="SELECT result_json FROM sync_operations WHERE operation_id=$id";prior.Parameters.AddWithValue("$id",id);var old=await prior.ExecuteScalarAsync();if(old is string json){var doc=JsonDocument.Parse(json);var priorResult=doc.RootElement.EnumerateObject().ToDictionary(x=>x.Name,x=>(object?)x.Value.Clone());priorResult["duplicate"]=true;await tx.CommitAsync();return priorResult;}}
        object result;
        if(kind=="settings_set"){
            var key=Get("key");var value=Clip(Get("value"),500);
            if(!new[]{"currency","shop_name","shop_phone","shop_address","theme"}.Contains(key))throw new ArgumentException("کلید تنظیمات معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="INSERT INTO app_settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            c.Parameters.AddWithValue("$key",key);c.Parameters.AddWithValue("$value",value);await c.ExecuteNonQueryAsync();
            result=new {key,value,updated=true,duplicate=false};
        } else if(kind=="customer"){
            var first=Clip(Get("first_name"),75);var last=Clip(Get("last_name"),75);var phone=Clip(Get("phone"),40);
            if(first.Length==0||last.Length==0||phone.Length==0)throw new ArgumentException("نام، نام خانوادگی و شماره تماس مشتری الزامی است");
            await using var exists=db.CreateCommand();exists.Transaction=tx;exists.CommandText="SELECT id FROM customers WHERE client_ref=$ref";exists.Parameters.AddWithValue("$ref",reference);
            var priorCustomer=await exists.ExecuteScalarAsync();
            if(priorCustomer is not null) result=new {id=Convert.ToInt64(priorCustomer),duplicate=true};
            else {
                await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="INSERT INTO customers(name,first_name,last_name,phone,address,client_ref) VALUES($name,$first,$last,$phone,$address,$ref);SELECT last_insert_rowid();";
                c.Parameters.AddWithValue("$name",$"{first} {last}");c.Parameters.AddWithValue("$first",first);c.Parameters.AddWithValue("$last",last);c.Parameters.AddWithValue("$phone",phone);c.Parameters.AddWithValue("$address",Clip(Get("address"),300));c.Parameters.AddWithValue("$ref",reference);
                result=new {id=Convert.ToInt64(await c.ExecuteScalarAsync()),duplicate=false};
            }
        } else if(kind=="item"){
            var sku=Clip(Get("sku"),60);var name=Clip(Get("name"),150);
            var qty=op.TryGetProperty("qty",out var qv)&&qv.TryGetInt32(out var q)?q:0;
            var cost=op.TryGetProperty("cost",out var cv)&&cv.TryGetInt64(out var cst)?cst:0;
            var price=op.TryGetProperty("price",out var pv)&&pv.TryGetInt64(out var pr)?pr:0;
            if(name.Length==0)throw new ArgumentException("نام کالا الزامی است");
            if(qty<0||cost<0||price<0)throw new ArgumentException("مقادیر کالا نمی‌توانند منفی باشند");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="INSERT INTO items(sku,name,qty,cost,price) VALUES($sku,$name,$qty,$cost,$price);SELECT last_insert_rowid();";
            c.Parameters.AddWithValue("$sku",sku.Length==0?DBNull.Value:sku);c.Parameters.AddWithValue("$name",name);c.Parameters.AddWithValue("$qty",qty);c.Parameters.AddWithValue("$cost",cost);c.Parameters.AddWithValue("$price",price);
            try {
                var itemId=Convert.ToInt64(await c.ExecuteScalarAsync());
                if(sku.Length==0){sku=$"ITM-{itemId:000000}";await using var code=db.CreateCommand();code.Transaction=tx;code.CommandText="UPDATE items SET sku=$sku WHERE id=$id";code.Parameters.AddWithValue("$sku",sku);code.Parameters.AddWithValue("$id",itemId);await code.ExecuteNonQueryAsync();}
                if(qty>0){await using var log=db.CreateCommand();log.Transaction=tx;log.CommandText="INSERT INTO stock_log(item_id,change_qty,reason,created_at) VALUES($id,$qty,'موجودی اولیه',$now)";log.Parameters.AddWithValue("$id",itemId);log.Parameters.AddWithValue("$qty",qty);log.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await log.ExecuteNonQueryAsync();}
                result=new {id=itemId,sku,duplicate=false};
            } catch(SqliteException ex) when(ex.SqliteErrorCode==19) { throw new ArgumentException("کد کالا تکراری است"); }
        } else if(kind=="job"){
            await using var existing=db.CreateCommand();existing.Transaction=tx;
            existing.CommandText="SELECT id,order_code FROM jobs WHERE client_ref=$ref";
            existing.Parameters.AddWithValue("$ref",reference);
            await using var oldJob=await existing.ExecuteReaderAsync();
            if(await oldJob.ReadAsync()){result=new {id=oldJob.GetInt64(0),order_code=oldJob.IsDBNull(1)?"":oldJob.GetString(1),duplicate=true};}
            else{
                await oldJob.DisposeAsync();
                var customerRef=Get("customer_ref");long customerId=op.TryGetProperty("customer_id",out var cj)&&cj.TryGetInt64(out var cid)?cid:0;
                await using var customer=db.CreateCommand();customer.Transaction=tx;
                customer.CommandText=customerRef.Length>0?"SELECT id FROM customers WHERE client_ref=$ref":"SELECT id FROM customers WHERE id=$id";
                if(customerRef.Length>0)customer.Parameters.AddWithValue("$ref",customerRef);else customer.Parameters.AddWithValue("$id",customerId);
                var found=await customer.ExecuteScalarAsync();
                if(found is null)throw new ArgumentException("ابتدا مشتری مرتبط باید همگام‌سازی شود");
                var checks=JsonSerializer.Serialize(ReadTextArray(op,"checks",40,100));
                var physical=JsonSerializer.Serialize(ReadTextArray(op,"physical_conditions",40,120));
                var power=Get("power_state","ثبت نشده");
                if(!new[]{"روشن","خاموش","ثبت نشده"}.Contains(power))throw new ArgumentException("وضعیت روشن یا خاموش بودن دستگاه معتبر نیست");
                await using var add=db.CreateCommand();add.Transaction=tx;
                add.CommandText="INSERT INTO jobs(client_ref,customer_id,device,problem,intake_checks,diagnosed_fault,estimate_parts,estimate_labor,power_state,physical_condition,created_at) VALUES($ref,$customer,$device,$problem,$checks,$diagnosis,$parts,$labor,$power,$physical,$now);SELECT last_insert_rowid();";
                add.Parameters.AddWithValue("$ref",reference);add.Parameters.AddWithValue("$customer",Convert.ToInt64(found));add.Parameters.AddWithValue("$device",Clip(Get("device"),150));add.Parameters.AddWithValue("$problem",Clip(Get("reported"),700));add.Parameters.AddWithValue("$checks",checks);add.Parameters.AddWithValue("$diagnosis",Clip(Get("diagnosis"),700));add.Parameters.AddWithValue("$parts",Math.Max(0,op.TryGetProperty("estimate_parts",out var ep)&&ep.TryGetInt64(out var pv)?pv:0));add.Parameters.AddWithValue("$labor",Math.Max(0,op.TryGetProperty("estimate_labor",out var el)&&el.TryGetInt64(out var lv)?lv:0));add.Parameters.AddWithValue("$power",power);add.Parameters.AddWithValue("$physical",physical);add.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                var jobId=Convert.ToInt64(await add.ExecuteScalarAsync());var code=$"SM-{DateTime.Now:yyyy}-{jobId:000000}";
                await using var codeCmd=db.CreateCommand();codeCmd.Transaction=tx;codeCmd.CommandText="UPDATE jobs SET order_code=$code WHERE id=$id";codeCmd.Parameters.AddWithValue("$code",code);codeCmd.Parameters.AddWithValue("$id",jobId);await codeCmd.ExecuteNonQueryAsync();
                result=new {id=jobId,order_code=code,duplicate=false};
            }
        } else if(kind=="stock_receipt"){
            var item=op.TryGetProperty("item_id",out var ii)&&ii.TryGetInt64(out var itemId)?itemId:0;
            var qty=op.TryGetProperty("qty",out var qv)&&qv.TryGetInt32(out var q)?q:0;
            if(item<=0||qty<=0)throw new ArgumentException("کالا و تعداد ورود باید معتبر باشند");
            await using var stock=db.CreateCommand();stock.Transaction=tx;stock.CommandText="UPDATE items SET qty=qty+$qty WHERE id=$id";stock.Parameters.AddWithValue("$qty",qty);stock.Parameters.AddWithValue("$id",item);
            if(await stock.ExecuteNonQueryAsync()==0)throw new ArgumentException("کالا پیدا نشد");
            await using var log=db.CreateCommand();log.Transaction=tx;log.CommandText="INSERT INTO stock_log(item_id,change_qty,reason,created_at) VALUES($id,$qty,$reason,$now)";log.Parameters.AddWithValue("$id",item);log.Parameters.AddWithValue("$qty",qty);log.Parameters.AddWithValue("$reason",Clip(Get("reason","ورود کالا از دستگاه متصل"),200));log.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await log.ExecuteNonQueryAsync();
            result=new {item_id=item,received=qty,duplicate=false};
        } else if(kind=="job_intake"){
            var job=op.TryGetProperty("job_id",out var ji)&&ji.TryGetInt64(out var jv)?jv:0;
            if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            var checks=ReadTextArray(op,"checks",40,100);
            var physical=ReadTextArray(op,"physical_conditions",40,120);
            var power=Get("power_state");
            if(power!=""&&!new[]{"روشن","خاموش"}.Contains(power))throw new ArgumentException("وضعیت روشن یا خاموش بودن دستگاه معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;
            c.CommandText="UPDATE jobs SET problem=$problem,intake_checks=$checks,diagnosed_fault=$diagnosis,estimate_parts=$parts,estimate_labor=$labor,power_state=$power,physical_condition=$physical WHERE id=$id";
            c.Parameters.AddWithValue("$problem",Clip(Get("reported"),700));c.Parameters.AddWithValue("$checks",JsonSerializer.Serialize(checks));c.Parameters.AddWithValue("$diagnosis",Clip(Get("diagnosis"),700));
            c.Parameters.AddWithValue("$parts",Math.Max(0,LongValue(op,"estimate_parts")));c.Parameters.AddWithValue("$labor",Math.Max(0,LongValue(op,"estimate_labor")));
            c.Parameters.AddWithValue("$power",power);c.Parameters.AddWithValue("$physical",JsonSerializer.Serialize(physical));c.Parameters.AddWithValue("$id",job);
            if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");
            result=new {job_id=job,updated=true,duplicate=false};
        } else if(kind=="consume"){
            var job=LongValue(op,"job_id");
            if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            if(!op.TryGetProperty("items",out var lines)||lines.ValueKind!=JsonValueKind.Array||lines.GetArrayLength()==0)throw new ArgumentException("سبد اقلام خالی است");
            var merged=new Dictionary<long,int>();
            foreach(var line in lines.EnumerateArray()){
                var itemId=LongValue(line,"item_id");var quantity=IntValue(line,"qty");
                if(itemId<=0||quantity<=0)throw new ArgumentException("تعداد هر کالا باید عدد صحیح مثبت باشد");
                merged[itemId]=merged.GetValueOrDefault(itemId)+quantity;
            }
            await using(var exists=db.CreateCommand()){exists.Transaction=tx;exists.CommandText="SELECT 1 FROM jobs WHERE id=$id";exists.Parameters.AddWithValue("$id",job);if(await exists.ExecuteScalarAsync() is null)throw new ArgumentException("پرونده پیدا نشد");}
            foreach(var pair in merged){
                await using var item=db.CreateCommand();item.Transaction=tx;item.CommandText="SELECT name,qty,price,cost FROM items WHERE id=$id";item.Parameters.AddWithValue("$id",pair.Key);
                await using var rd=await item.ExecuteReaderAsync();if(!await rd.ReadAsync())throw new ArgumentException($"کالای {pair.Key} پیدا نشد");
                var name=rd.GetString(0);var available=rd.GetInt32(1);var price=rd.GetInt64(2);var cost=rd.GetInt64(3);await rd.DisposeAsync();
                if(available<pair.Value)throw new ArgumentException($"موجودی {name} کافی نیست؛ موجودی: {available}، درخواست: {pair.Value}");
                await using(var update=db.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE items SET qty=qty-$qty WHERE id=$id";update.Parameters.AddWithValue("$qty",pair.Value);update.Parameters.AddWithValue("$id",pair.Key);await update.ExecuteNonQueryAsync();}
                await using(var add=db.CreateCommand()){add.Transaction=tx;add.CommandText="INSERT INTO job_items(job_id,item_id,qty,unit_price,unit_cost) VALUES($job,$item,$qty,$price,$cost)";add.Parameters.AddWithValue("$job",job);add.Parameters.AddWithValue("$item",pair.Key);add.Parameters.AddWithValue("$qty",pair.Value);add.Parameters.AddWithValue("$price",price);add.Parameters.AddWithValue("$cost",cost);await add.ExecuteNonQueryAsync();}
                await using(var log=db.CreateCommand()){log.Transaction=tx;log.CommandText="INSERT INTO stock_log(item_id,change_qty,reason,created_at) VALUES($item,$qty,$reason,$now)";log.Parameters.AddWithValue("$item",pair.Key);log.Parameters.AddWithValue("$qty",-pair.Value);log.Parameters.AddWithValue("$reason",$"مصرف پرونده #{job}");log.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await log.ExecuteNonQueryAsync();}
            }
            result=new {job_id=job,lines=merged.Count,duplicate=false};
        } else if(kind=="job_save"){
            var job=LongValue(op,"job_id");var labor=LongValue(op,"labor");var discount=LongValue(op,"discount");var paid=LongValue(op,"paid");var status=Get("status");
            if(job<=0||labor<0||discount<0||paid<0)throw new ArgumentException("مقادیر مالی پرونده معتبر نیستند");
            if(!new[]{"در انتظار","در حال تعمیر","تکمیل شده","تحویل شده"}.Contains(status))throw new ArgumentException("وضعیت پرونده معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="SELECT COALESCE(SUM(qty*unit_price),0) FROM job_items WHERE job_id=$id";c.Parameters.AddWithValue("$id",job);
            var parts=Convert.ToInt64(await c.ExecuteScalarAsync());var total=parts+labor-discount;
            if(total<0)throw new ArgumentException("تخفیف نمی‌تواند بیشتر از مجموع اقلام و دستمزد باشد");
            if(paid>total)throw new ArgumentException("مبلغ پرداختی نمی‌تواند بیشتر از مبلغ نهایی باشد");
            await using var save=db.CreateCommand();save.Transaction=tx;save.CommandText="UPDATE jobs SET labor=$labor,discount=$discount,paid=$paid,status=$status WHERE id=$id";
            save.Parameters.AddWithValue("$labor",labor);save.Parameters.AddWithValue("$discount",discount);save.Parameters.AddWithValue("$paid",paid);save.Parameters.AddWithValue("$status",status);save.Parameters.AddWithValue("$id",job);
            if(await save.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");
            result=new {job_id=job,total,paid,status,duplicate=false};
        } else if(kind=="customer_update"){
            var customer=LongValue(op,"customer_id");var first=Clip(Get("first_name"),75);var last=Clip(Get("last_name"),75);var phone=Clip(Get("phone"),40);
            if(customer<=0||first.Length==0||last.Length==0||phone.Length==0)throw new ArgumentException("نام، نام خانوادگی و شماره تماس الزامی است");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="UPDATE customers SET first_name=$first,last_name=$last,name=$name,phone=$phone,address=$address,notes=$notes WHERE id=$id";
            c.Parameters.AddWithValue("$first",first);c.Parameters.AddWithValue("$last",last);c.Parameters.AddWithValue("$name",$"{first} {last}");c.Parameters.AddWithValue("$phone",phone);c.Parameters.AddWithValue("$address",Clip(Get("address"),300));c.Parameters.AddWithValue("$notes",Clip(Get("notes"),2000));c.Parameters.AddWithValue("$id",customer);
            if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("مشتری پیدا نشد");
            result=new {customer_id=customer,updated=true,duplicate=false};
        } else if(kind=="customer_delete"){
            var customer=LongValue(op,"customer_id");if(customer<=0)throw new ArgumentException("مشتری معتبر نیست");
            await using var linked=db.CreateCommand();linked.Transaction=tx;linked.CommandText="SELECT 1 FROM jobs WHERE customer_id=$id LIMIT 1";linked.Parameters.AddWithValue("$id",customer);
            if(await linked.ExecuteScalarAsync() is not null)throw new ArgumentException("برای این مشتری پرونده تعمیر وجود دارد؛ ابتدا پرونده‌های مرتبط را تعیین تکلیف کنید");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="DELETE FROM customers WHERE id=$id";c.Parameters.AddWithValue("$id",customer);
            if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("مشتری پیدا نشد");
            result=new {customer_id=customer,deleted=true,duplicate=false};
        } else if(kind=="job_update"){
            var job=LongValue(op,"job_id");if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="UPDATE jobs SET device=$device,problem=$problem,notes=$notes WHERE id=$id";
            c.Parameters.AddWithValue("$device",Clip(Get("device"),150));c.Parameters.AddWithValue("$problem",Clip(Get("problem"),700));c.Parameters.AddWithValue("$notes",Clip(Get("notes"),2000));c.Parameters.AddWithValue("$id",job);
            if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");
            result=new {job_id=job,updated=true,duplicate=false};
        } else if(kind=="job_delete"){
            var job=LongValue(op,"job_id");if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            await using var linesCmd=db.CreateCommand();linesCmd.Transaction=tx;linesCmd.CommandText="SELECT item_id,qty FROM job_items WHERE job_id=$id";linesCmd.Parameters.AddWithValue("$id",job);
            var used=new List<(long item,int qty)>();await using(var rd=await linesCmd.ExecuteReaderAsync()){while(await rd.ReadAsync())used.Add((rd.GetInt64(0),rd.GetInt32(1)));}
            foreach(var line in used){
                await using(var update=db.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE items SET qty=qty+$qty WHERE id=$id";update.Parameters.AddWithValue("$qty",line.qty);update.Parameters.AddWithValue("$id",line.item);await update.ExecuteNonQueryAsync();}
                await using(var log=db.CreateCommand()){log.Transaction=tx;log.CommandText="INSERT INTO stock_log(item_id,change_qty,reason,created_at) VALUES($id,$qty,$reason,$now)";log.Parameters.AddWithValue("$id",line.item);log.Parameters.AddWithValue("$qty",line.qty);log.Parameters.AddWithValue("$reason",$"بازگشت موجودی با حذف پرونده {job}");log.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await log.ExecuteNonQueryAsync();}
            }
            await using(var delLines=db.CreateCommand()){delLines.Transaction=tx;delLines.CommandText="DELETE FROM job_items WHERE job_id=$id";delLines.Parameters.AddWithValue("$id",job);await delLines.ExecuteNonQueryAsync();}
            await using(var del=db.CreateCommand()){del.Transaction=tx;del.CommandText="DELETE FROM jobs WHERE id=$id";del.Parameters.AddWithValue("$id",job);if(await del.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");}
            result=new {job_id=job,deleted=true,duplicate=false};
        } else if(kind=="job_status"||kind=="job_payment"){
            var job=op.TryGetProperty("job_id",out var j)&&j.TryGetInt64(out var n)?n:0;
            if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;
            if(kind=="job_payment"){var paid=op.GetProperty("paid").GetInt64();if(paid<0)throw new ArgumentException("مبلغ پرداخت معتبر نیست");c.CommandText="UPDATE jobs SET paid=$v WHERE id=$id";c.Parameters.AddWithValue("$v",paid);result=new {job_id=job,paid,duplicate=false};}
            else{var status=Get("status");if(!new[]{"در انتظار","در حال تعمیر","تکمیل شده","تحویل شده"}.Contains(status))throw new ArgumentException("وضعیت پرونده معتبر نیست");c.CommandText="UPDATE jobs SET status=$v WHERE id=$id";c.Parameters.AddWithValue("$v",status);result=new {job_id=job,status,duplicate=false};}
            c.Parameters.AddWithValue("$id",job);if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");
        } else if(kind=="consume") throw new ArgumentException("مصرف موجودی فقط با تأیید زنده سیستم اصلی مجاز است");
        else throw new ArgumentException("این عملیات هنوز در نسخه .NET پیاده‌سازی نشده است");
        await using(var save=db.CreateCommand()){save.Transaction=tx;save.CommandText="INSERT INTO sync_operations(operation_id,device_id,kind,result_json,created_at) VALUES($id,$device,$kind,$json,$now)";save.Parameters.AddWithValue("$id",id);save.Parameters.AddWithValue("$device",device);save.Parameters.AddWithValue("$kind",kind);save.Parameters.AddWithValue("$json",JsonSerializer.Serialize(result));save.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await save.ExecuteNonQueryAsync();}
        await using(var audit=db.CreateCommand()){audit.Transaction=tx;audit.CommandText="INSERT INTO sync_audit(device_id,action,operation_id,created_at) VALUES($device,$action,$id,$now)";audit.Parameters.AddWithValue("$device",device);audit.Parameters.AddWithValue("$action",kind);audit.Parameters.AddWithValue("$id",id);audit.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await audit.ExecuteNonQueryAsync();}
        await tx.CommitAsync();return result;
    }
}


sealed class BackupWorker : BackgroundService
{
    private readonly string _connectionString;
    private readonly string _root;
    public BackupWorker(string connectionString,string root){_connectionString=connectionString;_root=root;}
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try {
                var dir=Path.Combine(_root,"backups");Directory.CreateDirectory(dir);
                var backups=Directory.GetFiles(dir,"shopmanager-master-*.sqlite3").Select(path=>new FileInfo(path)).OrderByDescending(file=>file.LastWriteTimeUtc).ToList();
                if(backups.Count==0||DateTime.UtcNow-backups[0].LastWriteTimeUtc>=TimeSpan.FromHours(24))
                    await Store.CreateBackup(_connectionString,_root);
            } catch { /* A failed scheduled backup must not stop the LAN server. */ }
            try { await Task.Delay(TimeSpan.FromMinutes(30),stoppingToken); }
            catch(OperationCanceledException){break;}
        }
    }
}
,2);if(parts.Length!=2||parts[0].Length!=32||parts[1].Length!=64)return false;
        var candidate=Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password),Encoding.UTF8.GetBytes(parts[0]),240000,HashAlgorithmName.SHA256,32)).ToLowerInvariant();
        try{return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(candidate),Convert.FromHexString(parts[1]));}catch{return false;}
    }
    public static async Task<object> ListDevices(string cs)
    {
        await using var db=new SqliteConnection(cs);await db.OpenAsync();
        var rows=new List<object>();await using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT id,name,created_at,last_seen_at,revoked FROM paired_devices ORDER BY created_at DESC";
        await using var rd=await cmd.ExecuteReaderAsync();
        while(await rd.ReadAsync())rows.Add(new {id=rd.GetString(0),name=rd.GetString(1),created_at=rd.GetString(2),last_seen_at=rd.IsDBNull(3)?null:rd.GetString(3),revoked=rd.GetInt32(4)});
        return rows;
    }
    public static async Task RevokeDevice(string cs,string id)
    {
        await using var db=new SqliteConnection(cs);await db.OpenAsync();await using var tx=db.BeginTransaction();
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="UPDATE paired_devices SET revoked=1 WHERE id=$id";cmd.Parameters.AddWithValue("$id",id);
        if(await cmd.ExecuteNonQueryAsync()==0)throw new ArgumentException("دستگاه پیدا نشد");
        await using(var audit=db.CreateCommand()){audit.Transaction=tx;audit.CommandText="INSERT INTO sync_audit(device_id,action,created_at) VALUES($id,'revoked',$now)";audit.Parameters.AddWithValue("$id",id);audit.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await audit.ExecuteNonQueryAsync();}
        await tx.CommitAsync();
    }
    public static object ListBackups(string root)
    {
        var dir=Path.Combine(root,"backups");Directory.CreateDirectory(dir);
        return Directory.GetFiles(dir,"shopmanager-master-*.sqlite3").Select(path=>new FileInfo(path))
            .OrderByDescending(file=>file.LastWriteTimeUtc)
            .Select(file=>new {filename=file.Name,size_bytes=file.Length,modified_at=file.LastWriteTime.ToString("yyyy-MM-ddTHH:mm:ss")}).ToList();
    }
    public static async Task<object> RestoreBackup(string cs,string root,string filename)
    {
        var name=Clip(filename,180);
        if(name!=Path.GetFileName(name)||!name.StartsWith("shopmanager-master-",StringComparison.Ordinal)||!name.EndsWith(".sqlite3",StringComparison.Ordinal))
            throw new ArgumentException("نام فایل پشتیبان معتبر نیست");
        var dir=Path.GetFullPath(Path.Combine(root,"backups"));
        var sourcePath=Path.GetFullPath(Path.Combine(dir,name));
        if(!string.Equals(Path.GetDirectoryName(sourcePath),dir,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("مسیر فایل پشتیبان معتبر نیست");
        if(!File.Exists(sourcePath))throw new FileNotFoundException("نسخه پشتیبان انتخاب‌شده پیدا نشد");
        var readOnlyCs=new SqliteConnectionStringBuilder{DataSource=sourcePath,Mode=SqliteOpenMode.ReadOnly}.ToString();
        await using(var verify=new SqliteConnection(readOnlyCs)){
            await verify.OpenAsync();
            await using var integrity=verify.CreateCommand();integrity.CommandText="PRAGMA integrity_check";
            if(Convert.ToString(await integrity.ExecuteScalarAsync())!="ok")throw new ArgumentException("فایل پشتیبان سالم نیست");
            await using var tables=verify.CreateCommand();tables.CommandText="SELECT name FROM sqlite_master WHERE type='table'";
            var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using(var rd=await tables.ExecuteReaderAsync())while(await rd.ReadAsync())found.Add(rd.GetString(0));
            var required=new[]{"customers","items","jobs","job_items","stock_log","app_settings","paired_devices","sync_operations","sync_audit"};
            if(required.Any(table=>!found.Contains(table)))throw new ArgumentException("فایل انتخاب‌شده متعلق به پایگاه داده کامل ShopManager نیست");
        }
        await CreateBackup(cs,root);
        var safety=Directory.GetFiles(dir,"shopmanager-master-*.sqlite3").Select(path=>new FileInfo(path)).OrderByDescending(file=>file.LastWriteTimeUtc).First().Name;
        await using(var source=new SqliteConnection(readOnlyCs)){
            await source.OpenAsync();
            await using(var target=new SqliteConnection(cs)){
                await target.OpenAsync();source.BackupDatabase(target);
                await using var check=target.CreateCommand();check.CommandText="PRAGMA integrity_check";
                if(Convert.ToString(await check.ExecuteScalarAsync())!="ok")throw new InvalidOperationException("بررسی سلامت پایگاه داده پس از بازیابی ناموفق بود");
            }
        }
        await Initialize(cs);
        return new {restored=name,safety_backup=safety,integrity="ok"};
    }
    public static async Task<object> CreateBackup(string cs,string root)
    {
        var dir=Path.Combine(root,"backups");Directory.CreateDirectory(dir);
        var stamp=DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff");
        var destination=Path.Combine(dir,$"shopmanager-master-{stamp}.sqlite3");
        try {
            await using var source=new SqliteConnection(cs);await source.OpenAsync();
            var targetCs=new SqliteConnectionStringBuilder{DataSource=destination}.ToString();
            await using var target=new SqliteConnection(targetCs);await target.OpenAsync();
            source.BackupDatabase(target);
            await using var check=target.CreateCommand();check.CommandText="PRAGMA integrity_check";
            var integrity=Convert.ToString(await check.ExecuteScalarAsync());
            if(integrity!="ok")throw new InvalidOperationException("بررسی سلامت نسخه پشتیبان ناموفق بود");
            var files=Directory.GetFiles(dir,"shopmanager-master-*.sqlite3").Select(path=>new FileInfo(path)).OrderByDescending(file=>file.LastWriteTimeUtc).ToList();
            foreach(var old in files.Skip(30))old.Delete();
            var info=new FileInfo(destination);
            return new {filename=info.Name,size_bytes=info.Length,integrity="ok",retained=Math.Min(files.Count,30)};
        } catch { if(File.Exists(destination))File.Delete(destination);throw; }
    }
    public static async Task<object> Snapshot(string cs)
    {
        await using var db=new SqliteConnection(cs); await db.OpenAsync();
        return new { role="master", database_authority="master",
            customers=await Rows(db,"SELECT id,name,first_name,last_name,phone,address,notes,client_ref FROM customers ORDER BY id DESC"),
            items=await Rows(db,"SELECT id,sku,name,qty,cost,price FROM items ORDER BY id DESC"),
            jobs=await Rows(db,"SELECT j.*,c.name AS customer_name,c.first_name,c.last_name,c.phone,c.address FROM jobs j JOIN customers c ON c.id=j.customer_id ORDER BY j.id DESC"),
            stock_log=await Rows(db,"SELECT s.*,i.sku,i.name AS item_name FROM stock_log s JOIN items i ON i.id=s.item_id ORDER BY s.id DESC"),
            job_items=await Rows(db,"SELECT ji.*,i.sku,i.name AS item_name FROM job_items ji JOIN items i ON i.id=ji.item_id ORDER BY ji.id DESC"),
            server_time=DateTimeOffset.UtcNow };
    }
    static async Task<List<Dictionary<string,object?>>> Rows(SqliteConnection db,string sql)
    {
        var rows=new List<Dictionary<string,object?>>(); await using var cmd=db.CreateCommand();cmd.CommandText=sql;
        await using var rd=await cmd.ExecuteReaderAsync();
        while(await rd.ReadAsync()){var row=new Dictionary<string,object?>();for(int i=0;i<rd.FieldCount;i++)row[rd.GetName(i)]=rd.IsDBNull(i)?null:rd.GetValue(i);rows.Add(row);}
        return rows;
    }
    static string Clip(string? s, int max) { var v = (s ?? "").Trim(); return v.Length > max ? v[..max] : v; }
    static long LongValue(JsonElement obj,string key) => obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var v) && v.TryGetInt64(out var n) ? n : 0;
    static int IntValue(JsonElement obj,string key) => obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var v) && v.TryGetInt32(out var n) ? n : 0;
    static List<string> ReadTextArray(JsonElement obj,string key,int maxItems,int maxLength){
        if(!obj.TryGetProperty(key,out var v)||v.ValueKind!=JsonValueKind.Array)return new();
        if(v.GetArrayLength()>maxItems)throw new ArgumentException("فهرست ارسالی بیش از حد مجاز است");
        return v.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>Clip(x.GetString(),maxLength)).Where(x=>x.Length>0).Distinct().ToList();
    }
    public static async Task<object> Apply(string cs,JsonElement op,string device)
    {
        string Get(string key,string fallback="")=>op.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??fallback:fallback;
        if(op.ValueKind!=JsonValueKind.Object)throw new ArgumentException("اطلاعات درخواست معتبر نیست");
        var id=Get("operation_id",Get("ref"));var reference=Get("ref");var kind=Get("kind");
        if(id.Length<12||reference.Length<12)throw new ArgumentException("شناسه عملیات معتبر نیست");
        if(device!="local-master" && new[]{"job_intake","consume","job_save","customer_update","customer_delete","job_update","job_delete"}.Contains(kind))
            throw new ArgumentException("این عملیات فقط از سیستم اصلی ویندوز قابل انجام است");
        await using var db=new SqliteConnection(cs);await db.OpenAsync();await using var tx=db.BeginTransaction();
        await using(var prior=db.CreateCommand()){prior.Transaction=tx;prior.CommandText="SELECT result_json FROM sync_operations WHERE operation_id=$id";prior.Parameters.AddWithValue("$id",id);var old=await prior.ExecuteScalarAsync();if(old is string json){var doc=JsonDocument.Parse(json);var priorResult=doc.RootElement.EnumerateObject().ToDictionary(x=>x.Name,x=>(object?)x.Value.Clone());priorResult["duplicate"]=true;await tx.CommitAsync();return priorResult;}}
        object result;
        if(kind=="customer"){
            var first=Clip(Get("first_name"),75);var last=Clip(Get("last_name"),75);var phone=Clip(Get("phone"),40);
            if(first.Length==0||last.Length==0||phone.Length==0)throw new ArgumentException("نام، نام خانوادگی و شماره تماس مشتری الزامی است");
            await using var exists=db.CreateCommand();exists.Transaction=tx;exists.CommandText="SELECT id FROM customers WHERE client_ref=$ref";exists.Parameters.AddWithValue("$ref",reference);
            var priorCustomer=await exists.ExecuteScalarAsync();
            if(priorCustomer is not null) result=new {id=Convert.ToInt64(priorCustomer),duplicate=true};
            else {
                await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="INSERT INTO customers(name,first_name,last_name,phone,address,client_ref) VALUES($name,$first,$last,$phone,$address,$ref);SELECT last_insert_rowid();";
                c.Parameters.AddWithValue("$name",$"{first} {last}");c.Parameters.AddWithValue("$first",first);c.Parameters.AddWithValue("$last",last);c.Parameters.AddWithValue("$phone",phone);c.Parameters.AddWithValue("$address",Clip(Get("address"),300));c.Parameters.AddWithValue("$ref",reference);
                result=new {id=Convert.ToInt64(await c.ExecuteScalarAsync()),duplicate=false};
            }
        } else if(kind=="item"){
            var sku=Clip(Get("sku"),60);var name=Clip(Get("name"),150);
            var qty=op.TryGetProperty("qty",out var qv)&&qv.TryGetInt32(out var q)?q:0;
            var cost=op.TryGetProperty("cost",out var cv)&&cv.TryGetInt64(out var cst)?cst:0;
            var price=op.TryGetProperty("price",out var pv)&&pv.TryGetInt64(out var pr)?pr:0;
            if(name.Length==0)throw new ArgumentException("نام کالا الزامی است");
            if(qty<0||cost<0||price<0)throw new ArgumentException("مقادیر کالا نمی‌توانند منفی باشند");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="INSERT INTO items(sku,name,qty,cost,price) VALUES($sku,$name,$qty,$cost,$price);SELECT last_insert_rowid();";
            c.Parameters.AddWithValue("$sku",sku.Length==0?DBNull.Value:sku);c.Parameters.AddWithValue("$name",name);c.Parameters.AddWithValue("$qty",qty);c.Parameters.AddWithValue("$cost",cost);c.Parameters.AddWithValue("$price",price);
            try {
                var itemId=Convert.ToInt64(await c.ExecuteScalarAsync());
                if(sku.Length==0){sku=$"ITM-{itemId:000000}";await using var code=db.CreateCommand();code.Transaction=tx;code.CommandText="UPDATE items SET sku=$sku WHERE id=$id";code.Parameters.AddWithValue("$sku",sku);code.Parameters.AddWithValue("$id",itemId);await code.ExecuteNonQueryAsync();}
                if(qty>0){await using var log=db.CreateCommand();log.Transaction=tx;log.CommandText="INSERT INTO stock_log(item_id,change_qty,reason,created_at) VALUES($id,$qty,'موجودی اولیه',$now)";log.Parameters.AddWithValue("$id",itemId);log.Parameters.AddWithValue("$qty",qty);log.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await log.ExecuteNonQueryAsync();}
                result=new {id=itemId,sku,duplicate=false};
            } catch(SqliteException ex) when(ex.SqliteErrorCode==19) { throw new ArgumentException("کد کالا تکراری است"); }
        } else if(kind=="job"){
            await using var existing=db.CreateCommand();existing.Transaction=tx;
            existing.CommandText="SELECT id,order_code FROM jobs WHERE client_ref=$ref";
            existing.Parameters.AddWithValue("$ref",reference);
            await using var oldJob=await existing.ExecuteReaderAsync();
            if(await oldJob.ReadAsync()){result=new {id=oldJob.GetInt64(0),order_code=oldJob.IsDBNull(1)?"":oldJob.GetString(1),duplicate=true};}
            else{
                await oldJob.DisposeAsync();
                var customerRef=Get("customer_ref");long customerId=op.TryGetProperty("customer_id",out var cj)&&cj.TryGetInt64(out var cid)?cid:0;
                await using var customer=db.CreateCommand();customer.Transaction=tx;
                customer.CommandText=customerRef.Length>0?"SELECT id FROM customers WHERE client_ref=$ref":"SELECT id FROM customers WHERE id=$id";
                if(customerRef.Length>0)customer.Parameters.AddWithValue("$ref",customerRef);else customer.Parameters.AddWithValue("$id",customerId);
                var found=await customer.ExecuteScalarAsync();
                if(found is null)throw new ArgumentException("ابتدا مشتری مرتبط باید همگام‌سازی شود");
                var checks=JsonSerializer.Serialize(ReadTextArray(op,"checks",40,100));
                var physical=JsonSerializer.Serialize(ReadTextArray(op,"physical_conditions",40,120));
                var power=Get("power_state","ثبت نشده");
                if(!new[]{"روشن","خاموش","ثبت نشده"}.Contains(power))throw new ArgumentException("وضعیت روشن یا خاموش بودن دستگاه معتبر نیست");
                await using var add=db.CreateCommand();add.Transaction=tx;
                add.CommandText="INSERT INTO jobs(client_ref,customer_id,device,problem,intake_checks,diagnosed_fault,estimate_parts,estimate_labor,power_state,physical_condition,created_at) VALUES($ref,$customer,$device,$problem,$checks,$diagnosis,$parts,$labor,$power,$physical,$now);SELECT last_insert_rowid();";
                add.Parameters.AddWithValue("$ref",reference);add.Parameters.AddWithValue("$customer",Convert.ToInt64(found));add.Parameters.AddWithValue("$device",Clip(Get("device"),150));add.Parameters.AddWithValue("$problem",Clip(Get("reported"),700));add.Parameters.AddWithValue("$checks",checks);add.Parameters.AddWithValue("$diagnosis",Clip(Get("diagnosis"),700));add.Parameters.AddWithValue("$parts",Math.Max(0,op.TryGetProperty("estimate_parts",out var ep)&&ep.TryGetInt64(out var pv)?pv:0));add.Parameters.AddWithValue("$labor",Math.Max(0,op.TryGetProperty("estimate_labor",out var el)&&el.TryGetInt64(out var lv)?lv:0));add.Parameters.AddWithValue("$power",power);add.Parameters.AddWithValue("$physical",physical);add.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                var jobId=Convert.ToInt64(await add.ExecuteScalarAsync());var code=$"SM-{DateTime.Now:yyyy}-{jobId:000000}";
                await using var codeCmd=db.CreateCommand();codeCmd.Transaction=tx;codeCmd.CommandText="UPDATE jobs SET order_code=$code WHERE id=$id";codeCmd.Parameters.AddWithValue("$code",code);codeCmd.Parameters.AddWithValue("$id",jobId);await codeCmd.ExecuteNonQueryAsync();
                result=new {id=jobId,order_code=code,duplicate=false};
            }
        } else if(kind=="stock_receipt"){
            var item=op.TryGetProperty("item_id",out var ii)&&ii.TryGetInt64(out var itemId)?itemId:0;
            var qty=op.TryGetProperty("qty",out var qv)&&qv.TryGetInt32(out var q)?q:0;
            if(item<=0||qty<=0)throw new ArgumentException("کالا و تعداد ورود باید معتبر باشند");
            await using var stock=db.CreateCommand();stock.Transaction=tx;stock.CommandText="UPDATE items SET qty=qty+$qty WHERE id=$id";stock.Parameters.AddWithValue("$qty",qty);stock.Parameters.AddWithValue("$id",item);
            if(await stock.ExecuteNonQueryAsync()==0)throw new ArgumentException("کالا پیدا نشد");
            await using var log=db.CreateCommand();log.Transaction=tx;log.CommandText="INSERT INTO stock_log(item_id,change_qty,reason,created_at) VALUES($id,$qty,$reason,$now)";log.Parameters.AddWithValue("$id",item);log.Parameters.AddWithValue("$qty",qty);log.Parameters.AddWithValue("$reason",Clip(Get("reason","ورود کالا از دستگاه متصل"),200));log.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await log.ExecuteNonQueryAsync();
            result=new {item_id=item,received=qty,duplicate=false};
        } else if(kind=="job_intake"){
            var job=op.TryGetProperty("job_id",out var ji)&&ji.TryGetInt64(out var jv)?jv:0;
            if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            var checks=ReadTextArray(op,"checks",40,100);
            var physical=ReadTextArray(op,"physical_conditions",40,120);
            var power=Get("power_state");
            if(power!=""&&!new[]{"روشن","خاموش"}.Contains(power))throw new ArgumentException("وضعیت روشن یا خاموش بودن دستگاه معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;
            c.CommandText="UPDATE jobs SET problem=$problem,intake_checks=$checks,diagnosed_fault=$diagnosis,estimate_parts=$parts,estimate_labor=$labor,power_state=$power,physical_condition=$physical WHERE id=$id";
            c.Parameters.AddWithValue("$problem",Clip(Get("reported"),700));c.Parameters.AddWithValue("$checks",JsonSerializer.Serialize(checks));c.Parameters.AddWithValue("$diagnosis",Clip(Get("diagnosis"),700));
            c.Parameters.AddWithValue("$parts",Math.Max(0,LongValue(op,"estimate_parts")));c.Parameters.AddWithValue("$labor",Math.Max(0,LongValue(op,"estimate_labor")));
            c.Parameters.AddWithValue("$power",power);c.Parameters.AddWithValue("$physical",JsonSerializer.Serialize(physical));c.Parameters.AddWithValue("$id",job);
            if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");
            result=new {job_id=job,updated=true,duplicate=false};
        } else if(kind=="consume"){
            var job=LongValue(op,"job_id");
            if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            if(!op.TryGetProperty("items",out var lines)||lines.ValueKind!=JsonValueKind.Array||lines.GetArrayLength()==0)throw new ArgumentException("سبد اقلام خالی است");
            var merged=new Dictionary<long,int>();
            foreach(var line in lines.EnumerateArray()){
                var itemId=LongValue(line,"item_id");var quantity=IntValue(line,"qty");
                if(itemId<=0||quantity<=0)throw new ArgumentException("تعداد هر کالا باید عدد صحیح مثبت باشد");
                merged[itemId]=merged.GetValueOrDefault(itemId)+quantity;
            }
            await using(var exists=db.CreateCommand()){exists.Transaction=tx;exists.CommandText="SELECT 1 FROM jobs WHERE id=$id";exists.Parameters.AddWithValue("$id",job);if(await exists.ExecuteScalarAsync() is null)throw new ArgumentException("پرونده پیدا نشد");}
            foreach(var pair in merged){
                await using var item=db.CreateCommand();item.Transaction=tx;item.CommandText="SELECT name,qty,price,cost FROM items WHERE id=$id";item.Parameters.AddWithValue("$id",pair.Key);
                await using var rd=await item.ExecuteReaderAsync();if(!await rd.ReadAsync())throw new ArgumentException($"کالای {pair.Key} پیدا نشد");
                var name=rd.GetString(0);var available=rd.GetInt32(1);var price=rd.GetInt64(2);var cost=rd.GetInt64(3);await rd.DisposeAsync();
                if(available<pair.Value)throw new ArgumentException($"موجودی {name} کافی نیست؛ موجودی: {available}، درخواست: {pair.Value}");
                await using(var update=db.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE items SET qty=qty-$qty WHERE id=$id";update.Parameters.AddWithValue("$qty",pair.Value);update.Parameters.AddWithValue("$id",pair.Key);await update.ExecuteNonQueryAsync();}
                await using(var add=db.CreateCommand()){add.Transaction=tx;add.CommandText="INSERT INTO job_items(job_id,item_id,qty,unit_price,unit_cost) VALUES($job,$item,$qty,$price,$cost)";add.Parameters.AddWithValue("$job",job);add.Parameters.AddWithValue("$item",pair.Key);add.Parameters.AddWithValue("$qty",pair.Value);add.Parameters.AddWithValue("$price",price);add.Parameters.AddWithValue("$cost",cost);await add.ExecuteNonQueryAsync();}
                await using(var log=db.CreateCommand()){log.Transaction=tx;log.CommandText="INSERT INTO stock_log(item_id,change_qty,reason,created_at) VALUES($item,$qty,$reason,$now)";log.Parameters.AddWithValue("$item",pair.Key);log.Parameters.AddWithValue("$qty",-pair.Value);log.Parameters.AddWithValue("$reason",$"مصرف پرونده #{job}");log.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await log.ExecuteNonQueryAsync();}
            }
            result=new {job_id=job,lines=merged.Count,duplicate=false};
        } else if(kind=="job_save"){
            var job=LongValue(op,"job_id");var labor=LongValue(op,"labor");var discount=LongValue(op,"discount");var paid=LongValue(op,"paid");var status=Get("status");
            if(job<=0||labor<0||discount<0||paid<0)throw new ArgumentException("مقادیر مالی پرونده معتبر نیستند");
            if(!new[]{"در انتظار","در حال تعمیر","تکمیل شده","تحویل شده"}.Contains(status))throw new ArgumentException("وضعیت پرونده معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="SELECT COALESCE(SUM(qty*unit_price),0) FROM job_items WHERE job_id=$id";c.Parameters.AddWithValue("$id",job);
            var parts=Convert.ToInt64(await c.ExecuteScalarAsync());var total=parts+labor-discount;
            if(total<0)throw new ArgumentException("تخفیف نمی‌تواند بیشتر از مجموع اقلام و دستمزد باشد");
            if(paid>total)throw new ArgumentException("مبلغ پرداختی نمی‌تواند بیشتر از مبلغ نهایی باشد");
            await using var save=db.CreateCommand();save.Transaction=tx;save.CommandText="UPDATE jobs SET labor=$labor,discount=$discount,paid=$paid,status=$status WHERE id=$id";
            save.Parameters.AddWithValue("$labor",labor);save.Parameters.AddWithValue("$discount",discount);save.Parameters.AddWithValue("$paid",paid);save.Parameters.AddWithValue("$status",status);save.Parameters.AddWithValue("$id",job);
            if(await save.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");
            result=new {job_id=job,total,paid,status,duplicate=false};
        } else if(kind=="customer_update"){
            var customer=LongValue(op,"customer_id");var first=Clip(Get("first_name"),75);var last=Clip(Get("last_name"),75);var phone=Clip(Get("phone"),40);
            if(customer<=0||first.Length==0||last.Length==0||phone.Length==0)throw new ArgumentException("نام، نام خانوادگی و شماره تماس الزامی است");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="UPDATE customers SET first_name=$first,last_name=$last,name=$name,phone=$phone,address=$address,notes=$notes WHERE id=$id";
            c.Parameters.AddWithValue("$first",first);c.Parameters.AddWithValue("$last",last);c.Parameters.AddWithValue("$name",$"{first} {last}");c.Parameters.AddWithValue("$phone",phone);c.Parameters.AddWithValue("$address",Clip(Get("address"),300));c.Parameters.AddWithValue("$notes",Clip(Get("notes"),2000));c.Parameters.AddWithValue("$id",customer);
            if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("مشتری پیدا نشد");
            result=new {customer_id=customer,updated=true,duplicate=false};
        } else if(kind=="customer_delete"){
            var customer=LongValue(op,"customer_id");if(customer<=0)throw new ArgumentException("مشتری معتبر نیست");
            await using var linked=db.CreateCommand();linked.Transaction=tx;linked.CommandText="SELECT 1 FROM jobs WHERE customer_id=$id LIMIT 1";linked.Parameters.AddWithValue("$id",customer);
            if(await linked.ExecuteScalarAsync() is not null)throw new ArgumentException("برای این مشتری پرونده تعمیر وجود دارد؛ ابتدا پرونده‌های مرتبط را تعیین تکلیف کنید");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="DELETE FROM customers WHERE id=$id";c.Parameters.AddWithValue("$id",customer);
            if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("مشتری پیدا نشد");
            result=new {customer_id=customer,deleted=true,duplicate=false};
        } else if(kind=="job_update"){
            var job=LongValue(op,"job_id");if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="UPDATE jobs SET device=$device,problem=$problem,notes=$notes WHERE id=$id";
            c.Parameters.AddWithValue("$device",Clip(Get("device"),150));c.Parameters.AddWithValue("$problem",Clip(Get("problem"),700));c.Parameters.AddWithValue("$notes",Clip(Get("notes"),2000));c.Parameters.AddWithValue("$id",job);
            if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");
            result=new {job_id=job,updated=true,duplicate=false};
        } else if(kind=="job_delete"){
            var job=LongValue(op,"job_id");if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            await using var linesCmd=db.CreateCommand();linesCmd.Transaction=tx;linesCmd.CommandText="SELECT item_id,qty FROM job_items WHERE job_id=$id";linesCmd.Parameters.AddWithValue("$id",job);
            var used=new List<(long item,int qty)>();await using(var rd=await linesCmd.ExecuteReaderAsync()){while(await rd.ReadAsync())used.Add((rd.GetInt64(0),rd.GetInt32(1)));}
            foreach(var line in used){
                await using(var update=db.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE items SET qty=qty+$qty WHERE id=$id";update.Parameters.AddWithValue("$qty",line.qty);update.Parameters.AddWithValue("$id",line.item);await update.ExecuteNonQueryAsync();}
                await using(var log=db.CreateCommand()){log.Transaction=tx;log.CommandText="INSERT INTO stock_log(item_id,change_qty,reason,created_at) VALUES($id,$qty,$reason,$now)";log.Parameters.AddWithValue("$id",line.item);log.Parameters.AddWithValue("$qty",line.qty);log.Parameters.AddWithValue("$reason",$"بازگشت موجودی با حذف پرونده {job}");log.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await log.ExecuteNonQueryAsync();}
            }
            await using(var delLines=db.CreateCommand()){delLines.Transaction=tx;delLines.CommandText="DELETE FROM job_items WHERE job_id=$id";delLines.Parameters.AddWithValue("$id",job);await delLines.ExecuteNonQueryAsync();}
            await using(var del=db.CreateCommand()){del.Transaction=tx;del.CommandText="DELETE FROM jobs WHERE id=$id";del.Parameters.AddWithValue("$id",job);if(await del.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");}
            result=new {job_id=job,deleted=true,duplicate=false};
        } else if(kind=="job_status"||kind=="job_payment"){
            var job=op.TryGetProperty("job_id",out var j)&&j.TryGetInt64(out var n)?n:0;
            if(job<=0)throw new ArgumentException("پرونده معتبر نیست");
            await using var c=db.CreateCommand();c.Transaction=tx;
            if(kind=="job_payment"){var paid=op.GetProperty("paid").GetInt64();if(paid<0)throw new ArgumentException("مبلغ پرداخت معتبر نیست");c.CommandText="UPDATE jobs SET paid=$v WHERE id=$id";c.Parameters.AddWithValue("$v",paid);result=new {job_id=job,paid,duplicate=false};}
            else{var status=Get("status");if(!new[]{"در انتظار","در حال تعمیر","تکمیل شده","تحویل شده"}.Contains(status))throw new ArgumentException("وضعیت پرونده معتبر نیست");c.CommandText="UPDATE jobs SET status=$v WHERE id=$id";c.Parameters.AddWithValue("$v",status);result=new {job_id=job,status,duplicate=false};}
            c.Parameters.AddWithValue("$id",job);if(await c.ExecuteNonQueryAsync()==0)throw new ArgumentException("پرونده پیدا نشد");
        } else if(kind=="consume") throw new ArgumentException("مصرف موجودی فقط با تأیید زنده سیستم اصلی مجاز است");
        else throw new ArgumentException("این عملیات هنوز در نسخه .NET پیاده‌سازی نشده است");
        await using(var save=db.CreateCommand()){save.Transaction=tx;save.CommandText="INSERT INTO sync_operations(operation_id,device_id,kind,result_json,created_at) VALUES($id,$device,$kind,$json,$now)";save.Parameters.AddWithValue("$id",id);save.Parameters.AddWithValue("$device",device);save.Parameters.AddWithValue("$kind",kind);save.Parameters.AddWithValue("$json",JsonSerializer.Serialize(result));save.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await save.ExecuteNonQueryAsync();}
        await using(var audit=db.CreateCommand()){audit.Transaction=tx;audit.CommandText="INSERT INTO sync_audit(device_id,action,operation_id,created_at) VALUES($device,$action,$id,$now)";audit.Parameters.AddWithValue("$device",device);audit.Parameters.AddWithValue("$action",kind);audit.Parameters.AddWithValue("$id",id);audit.Parameters.AddWithValue("$now",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));await audit.ExecuteNonQueryAsync();}
        await tx.CommitAsync();return result;
    }
}


sealed class BackupWorker : BackgroundService
{
    private readonly string _connectionString;
    private readonly string _root;
    public BackupWorker(string connectionString,string root){_connectionString=connectionString;_root=root;}
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try {
                var dir=Path.Combine(_root,"backups");Directory.CreateDirectory(dir);
                var backups=Directory.GetFiles(dir,"shopmanager-master-*.sqlite3").Select(path=>new FileInfo(path)).OrderByDescending(file=>file.LastWriteTimeUtc).ToList();
                if(backups.Count==0||DateTime.UtcNow-backups[0].LastWriteTimeUtc>=TimeSpan.FromHours(24))
                    await Store.CreateBackup(_connectionString,_root);
            } catch { /* A failed scheduled backup must not stop the LAN server. */ }
            try { await Task.Delay(TimeSpan.FromMinutes(30),stoppingToken); }
            catch(OperationCanceledException){break;}
        }
    }
}
