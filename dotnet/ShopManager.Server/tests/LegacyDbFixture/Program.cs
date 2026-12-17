using Microsoft.Data.Sqlite;

if (args.Length != 1) throw new ArgumentException("Expected the isolated ShopManager data directory.");
var root = Path.GetFullPath(args[0]);
Directory.CreateDirectory(root);
var path = Path.Combine(root, "shopmanager.sqlite3");
if (File.Exists(path)) File.Delete(path);

await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString());
await db.OpenAsync();
await using var cmd = db.CreateCommand();
cmd.CommandText = """
CREATE TABLE customers(id INTEGER PRIMARY KEY,name TEXT NOT NULL,phone TEXT DEFAULT '',address TEXT DEFAULT '',notes TEXT DEFAULT '');
CREATE TABLE items(id INTEGER PRIMARY KEY,sku TEXT UNIQUE,name TEXT NOT NULL,qty INTEGER NOT NULL DEFAULT 0,cost INTEGER NOT NULL DEFAULT 0,price INTEGER NOT NULL DEFAULT 0);
CREATE TABLE jobs(id INTEGER PRIMARY KEY,customer_id INTEGER NOT NULL REFERENCES customers(id),device TEXT NOT NULL DEFAULT '',problem TEXT DEFAULT '',status TEXT NOT NULL DEFAULT 'در انتظار',labor INTEGER NOT NULL DEFAULT 0,discount INTEGER NOT NULL DEFAULT 0,paid INTEGER NOT NULL DEFAULT 0,created_at TEXT NOT NULL,notes TEXT DEFAULT '');
CREATE TABLE job_items(id INTEGER PRIMARY KEY,job_id INTEGER NOT NULL REFERENCES jobs(id),item_id INTEGER NOT NULL REFERENCES items(id),qty INTEGER NOT NULL,unit_price INTEGER NOT NULL,unit_cost INTEGER NOT NULL);
CREATE TABLE stock_log(id INTEGER PRIMARY KEY,item_id INTEGER NOT NULL REFERENCES items(id),change_qty INTEGER NOT NULL,reason TEXT NOT NULL,created_at TEXT NOT NULL);
CREATE TABLE app_settings(key TEXT PRIMARY KEY,value TEXT NOT NULL DEFAULT '');
INSERT INTO customers(id,name,phone,address,notes) VALUES(1,'Legacy Customer','09120000000','Legacy Street','Keep this note');
INSERT INTO items(id,sku,name,qty,cost,price) VALUES(1,'','Legacy Part',4,100,200);
INSERT INTO jobs(id,customer_id,device,problem,status,labor,discount,paid,created_at,notes)
VALUES(1,1,'Legacy Phone','Legacy fault','در انتظار',50,0,0,'2023-05-01 12:00:00','Legacy job note');
""";
await cmd.ExecuteNonQueryAsync();
Console.WriteLine($"Legacy database fixture created: {path}");
