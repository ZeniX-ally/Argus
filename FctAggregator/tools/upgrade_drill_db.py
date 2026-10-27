"""升级演练用：打印 sqlite 库里已知各表的行数（JSON 一行）。

用法: python upgrade_drill_db.py <db>

表清单与 Db/Database.cs 幂等 Init 的建表清单保持一致（v3.58.0）。新增表时在这里补一段；
老库缺表（新版本新增）按缺失处理不报错。每条 SQL 都是内联字面量——表名不做动态拼接。
"""
import json
import sqlite3
import sys

db = sys.argv[1]
c = sqlite3.connect('file:' + db + '?mode=ro', uri=True)

out = {}

# 每条 SQL 独立 try：老库缺新表（幂等 Init 会补）按缺失处理，不影响其余表
try:
    out['app_meta'] = c.execute('select count(*) from app_meta').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['db_health_log'] = c.execute('select count(*) from db_health_log').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['db_slow_log'] = c.execute('select count(*) from db_slow_log').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['deviation_events'] = c.execute('select count(*) from deviation_events').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['device_samples_local'] = c.execute('select count(*) from device_samples_local').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['dismissed_todos'] = c.execute('select count(*) from dismissed_todos').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['fail_items'] = c.execute('select count(*) from fail_items').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['fct_program_backups'] = c.execute('select count(*) from fct_program_backups').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['maintenance_records'] = c.execute('select count(*) from maintenance_records').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['normal_models'] = c.execute('select count(*) from normal_models').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['parse_failure_log'] = c.execute('select count(*) from parse_failure_log').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['resolvers'] = c.execute('select count(*) from resolvers').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['tdms_features'] = c.execute('select count(*) from tdms_features').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['test_cycle'] = c.execute('select count(*) from test_cycle').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['test_measurements'] = c.execute('select count(*) from test_measurements').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['test_records'] = c.execute('select count(*) from test_records').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['todo_items'] = c.execute('select count(*) from todo_items').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['todo_rescan_ids'] = c.execute('select count(*) from todo_rescan_ids').fetchone()[0]
except sqlite3.OperationalError:
    pass
try:
    out['todo_sync_state'] = c.execute('select count(*) from todo_sync_state').fetchone()[0]
except sqlite3.OperationalError:
    pass

print(json.dumps(out, ensure_ascii=False, sort_keys=True))
