import sqlite3, uuid
from pathlib import Path
root = Path(__file__).parent / 'data'
database = next(root.glob('*.db'))
connection = sqlite3.connect(database)
team = connection.execute('SELECT Id FROM Team LIMIT 1').fetchone()[0]
rows = [(str(uuid.uuid4()),team,str(uuid.uuid4()),'2026-10-24T17:30:00.0000000Z','ReviewSeed','Warning' if i%10==0 else 'Info',0,f'Review seed {i:05}', '{}',0) for i in range(50000)]
connection.executemany('INSERT INTO RuntimeEvent(Id,TeamId,CorrelationId,TimestampUtc,Type,Severity,Detail,Summary,SafeDetailsJson,ByUser) VALUES(?,?,?,?,?,?,?,?,?,?)',rows)
connection.commit()
print('Seeded',len(rows),'events; total',connection.execute('SELECT COUNT(*) FROM RuntimeEvent').fetchone()[0])
connection.close()
