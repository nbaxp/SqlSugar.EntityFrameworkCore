using Xunit.Sdk;

// SQLite 测试隔离说明：
// 各测试类用独立的临时库文件，但 Microsoft.Data.Sqlite 的连接池与
// SqliteConnection.ClearAllPools() 都是**进程级全局**状态——并发跑时一个类清池
// 会破坏另一个类正在使用的连接，表现为偶发的 “database is locked / NOT NULL /
// EnsureCreated 失败” 等假失败（实测：全量跑偶发 1~2 例失败，重跑即过）。
// 因此这里关闭测试类之间的并行，消除共享全局状态的竞争。
[assembly: Xunit.v3.Parallelization(Mode = ParallelMode.None)]
