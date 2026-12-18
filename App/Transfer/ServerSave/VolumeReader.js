// Runs only in the installation's existing local image with its one data mount read-only.
const fs = require("node:fs");
try {
  const { path, queries } = JSON.parse(fs.readFileSync(0, "utf8"));
  const { DatabaseSync } = require("node:sqlite");
  const db = new DatabaseSync(path, { readOnly: true });
  try {
    db.exec("PRAGMA busy_timeout=3000; PRAGMA query_only=ON; BEGIN");
    const tables = new Set(db.prepare("SELECT name FROM sqlite_master WHERE type IN ('table','view')").all().map(row => row.name));
    const sets = queries.map(q => {
      if (!tables.has(q.Table)) {
        if (!q.Optional) throw Error("The server save has no " + q.Table + " table");
        return {Name:q.Name, Rows:null};
      }
      const stmt = db.prepare(tables.has(q.FastTable) ? q.FastSql : q.Sql);
      stmt.setReadBigInts(true);
      const rows = stmt.all().map(row => Object.values(row).map(v => v == null ? null : String(v)));
      return {Name:q.Name, Rows:rows};
    });
    db.exec("COMMIT");
    process.stdout.write(JSON.stringify(sets));
  } finally { db.close(); }
} catch (error) {
  process.stderr.write("Server save volume: " + error.message + "\n");
  process.exitCode = 1;
}
