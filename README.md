# RecycleBinManager

面向 Windows 高级用户的原生 `$Recycle.Bin`（per-FS / per-User）Web 管理器。

## 构建与运行

```powershell
# 1. 构建前端（产物自动输出至 src\RecycleBinManager.Server\wwwroot）
cd frontend
npm install
npm run build

# 2. 运行后端单元测试（全隔离临时目录，不触碰本机真实回收站）
cd ..
dotnet test RecycleBinManager.slnx -c Release

# 3. 直接启动本地 Web 服务（默认以 Wrapper 托管 + 标准权限启动，监听 http://127.0.0.1:5178 并自动打开浏览器）
dotnet run --project src\RecycleBinManager.Server\RecycleBinManager.Server.csproj -c Release

# 常用命令行参数：
#   --port <端口> / -p <端口>   指定固定监听端口（未指定时默认 5178，若占用则自动分配可用端口）
#   --host <地址>               指定监听地址（默认 127.0.0.1）
#   --no-open                   启动时不自动打开浏览器
#   --elevate                   启动时直接通过 UAC 以管理员权限运行工作进程
#   --worker / --no-wrapper     跳过命令行 Wrapper 直接运行单进程模式（调试用，不支持 Web UI 一键提权重启）
dotnet run --project src\RecycleBinManager.Server\RecycleBinManager.Server.csproj -c Release -- --port 8080 --no-open
```

## 权限与提权重启

程序默认以**标准用户权限**启动命令行 Wrapper，由其拉起并托管本地 Web 工作进程：
- 当扫描到权限受限的卷/其他用户 SID 目录，或批量操作/目录浏览/预览遇到系统权限不足时，Web UI 会主动提示并提供「以管理员身份重启」入口。
- 触发提权后，工作进程释放同一端口并以约定退出码退出，Wrapper 接管触发 Windows UAC 拉起管理员权限工作进程，Web UI 在原页面自动重连并重新扫描；若取消 UAC，Wrapper 会自动回退拉起标准权限工作进程。
- 在终端按 `Ctrl+C` 时，Wrapper 会通过本机控制通道通知工作进程（含已提权实例）优雅退出。

## 操作审计记录

所有变更类操作（永久删除、还原、提取含提取后删除、提权重启请求）均自动留存本地操作审计记录：
- **仅元数据与零内容读取（`metadata_only_no_content_read`）**：严格不读取也不保存任何文件内容；操作前通过 Windows 原生元数据 API（`CreateFileW` 零数据访问权限 + `GetFileInformationByHandleEx(FileIdInfo)` / `GetFileInformationByHandle`）采集 128-bit `FileId`、卷序列号、大小、创建/修改/访问时间、文件属性、`$I/$R` 信息与递归目录树（严格跳过重解析点/符号链接）。
- **树状前缀压缩与有界内存缓冲**：默认持久化至 `%LocalAppData%\RecycleBinManager\audit\`，采用月度追加 JSONL 索引（`index/yyyy-MM.jsonl`）与前缀压缩 + GZip 树状详情文件（`details/yyyy-MM/<auditId>.tree.json.gz`）；写入热路径经有界内存环形缓冲区削峰并在查询、提权重启及进程退出前强制刷盘，超大目录树直接流式压缩落盘。
- **Web UI 与导出**：点击顶栏「审计日志」可按操作类型、状态、关键字与时间范围检索记录，展开查看树状文件元信息并一键导出树状 JSON 或逐文件展平 CSV。

## 发布可执行文件

```powershell
# 框架依赖版（轻量）
dotnet publish src\RecycleBinManager.Server\RecycleBinManager.Server.csproj -c Release -r win-x64 --self-contained false -o publish\win-x64

# 单文件自包含版
dotnet publish src\RecycleBinManager.Server\RecycleBinManager.Server.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish\win-x64-single
```
