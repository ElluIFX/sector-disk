using Sector.Core;

namespace Sector.App;

internal sealed record SystemItemInfo(string Heading, string Category, string Summary, string Advice, string? InheritedFrom = null);

internal static class SystemItemGuide
{
    private static readonly Dictionary<string, SystemItemInfo> ExactFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pagefile.sys"] = new("// SYSTEM FILE", "虚拟内存",
            "Windows 虚拟内存页面文件，用于在物理内存紧张时暂存内存页并支持系统崩溃转储。",
            "受系统锁定无法直接删除；可在“系统属性 → 高级 → 性能设置 → 虚拟内存”中调整大小或迁移到其他磁盘。"),
        ["hiberfil.sys"] = new("// SYSTEM FILE", "休眠镜像",
            "Windows 休眠与快速启动镜像文件，通常占物理内存的 40% ~ 100%。",
            "无法直接删除；若不需要休眠与快速启动，可以管理员身份运行 `powercfg /h off` 彻底释放空间。"),
        ["swapfile.sys"] = new("// SYSTEM FILE", "应用交换文件",
            "Windows 为 UWP / 现代应用维护的专用交换文件，体积通常较小（几百 MiB）。",
            "由系统自动管理并锁定，随虚拟内存设置一同启停，无需手动删除。"),
        ["MEMORY.DMP"] = new("// SYSTEM DUMP", "内核转储",
            "Windows 蓝屏或内核崩溃时生成的完整内存转储文件，体积常达数 GiB，用于排障分析。",
            "若当前无需分析历史蓝屏问题，可直接删除或通过“系统 → 存储 → 临时文件”安全清理。"),
        ["DumpStack.log.tmp"] = new("// SYSTEM FILE", "崩溃转储日志",
            "Windows 内核崩溃转储辅助日志，由系统持续占用。",
            "体积很小且受系统保护，无法直接删除。"),
        ["Windows.edb"] = new("// SYSTEM INDEX", "搜索索引库",
            "Windows Search 维护的全文与文件搜索索引数据库，文件较多时可能膨胀至数 GiB。",
            "切勿直接强删；可在“设置 → 隐私和安全性 → 搜索 Windows → 高级索引选项”中重建索引或精简索引范围。"),
        ["$MFT"] = new("// SYSTEM METADATA", "NTFS 主文件表",
            "NTFS 主文件表（Master File Table），记录卷上全部文件与文件夹的元数据，通常不会自动收缩已分配空间。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$MFTMirr"] = new("// SYSTEM METADATA", "NTFS 元数据",
            "$MFT 前几条关键记录的备份镜像，用于主文件表受损时恢复。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$LogFile"] = new("// SYSTEM METADATA", "NTFS 事务日志",
            "NTFS 事务日志，用于在异常断电或系统崩溃后恢复文件系统一致性。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$Bitmap"] = new("// SYSTEM METADATA", "NTFS 簇位图",
            "记录卷上每个磁盘簇的已分配与空闲状态。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$BadClus"] = new("// SYSTEM METADATA", "NTFS 坏簇表",
            "记录磁盘上已标记损坏的簇，避免系统再次向坏道写入数据。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$Secure"] = new("// SYSTEM METADATA", "NTFS 安全描述符",
            "集中存储卷上文件与目录的 ACL 访问控制权限描述符。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$Boot"] = new("// SYSTEM METADATA", "NTFS 引导记录",
            "包含卷引导扇区与 NTFS 基础参数信息。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$AttrDef"] = new("// SYSTEM METADATA", "NTFS 属性定义",
            "定义 NTFS 支持的全部文件属性类型与约束。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$UpCase"] = new("// SYSTEM METADATA", "NTFS 大小写映射",
            "NTFS 内部用于文件名不区分大小写比较的 Unicode 映射表。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["$Volume"] = new("// SYSTEM METADATA", "NTFS 卷信息",
            "记录卷标、NTFS 版本号与卷状态标志。",
            "文件系统核心元数据，受系统保护且无法删除。"),
        ["ext4.vhdx"] = new("// VIRTUALIZATION", "WSL2 虚拟磁盘",
            "WSL2 Linux 发行版的虚拟硬盘镜像。Linux 内删除文件后，该文件默认不会自动缩小。",
            "切勿直接删除（会丢失对应 WSL 系统数据）；可关闭 WSL 后启用稀疏模式或用 `diskpart` 执行 `compact vdisk` 压缩空间。"),
        ["docker_data.vhdx"] = new("// VIRTUALIZATION", "Docker 虚拟磁盘",
            "Docker Desktop 存储容器、镜像与卷数据的虚拟硬盘，常占用数十 GiB。",
            "建议在终端执行 `docker system prune -a` 清理无用镜像与容器，再通过 WSL / diskpart 压缩该虚拟磁盘。")
    };

    private static readonly (string PathSuffix, SystemItemInfo Info)[] PathRules =
    [
        (@"\Windows\WinSxS", new("// SYSTEM FOLDER", "Windows 组件存储",
            "保存 Windows 系统组件、更新与多版本 DLL。大多数文件以硬链接映射到 System32，实际独占空间通常小于表观大小。",
            "严禁手动删除；可以管理员身份运行 `dism /Online /Cleanup-Image /StartComponentCleanup` 安全清理过期组件。")),
        (@"\Windows\Installer", new("// SYSTEM FOLDER", "安装程序缓存",
            "存储已安装软件的 MSI 安装包与 MSP 补丁缓存，用于程序修复、更新与卸载。",
            "切勿直接清空，否则会导致部分软件无法卸载或更新。")),
        (@"\Windows\SoftwareDistribution", new("// CACHE & TEMP", "系统更新缓存",
            "Windows Update 下载的更新安装包与历史记录缓存。",
            "若体积异常偏大，可先停止 `wuauserv` 服务后清理其中 `Download` 子目录，或通过系统“磁盘清理”移除。")),
        (@"\Windows\System32\DriverStore", new("// SYSTEM FOLDER", "驱动仓库",
            "集中存放系统当前及历史版本的硬件驱动程序包，显卡驱动多次更新后容易积累旧版本。",
            "不要直接删目录；可用 `pnputil /enum-drivers` 查看并用 `pnputil /delete-driver` 清理未使用的旧驱动。")),
        (@"\Windows\LiveKernelReports", new("// SYSTEM DUMP", "内核实时报告",
            "系统在驱动异常（如显卡 TDR 重置）时记录的实时内核转储，常含数百 MiB 至数 GiB 文件。",
            "若无需排查历史驱动异常，可安全删除其中的 `.dmp` 文件。")),
        (@"\Windows\Minidump", new("// SYSTEM DUMP", "蓝屏小型转储",
            "系统蓝屏时生成的小型崩溃转储文件目录。",
            "无需排查历史蓝屏时可安全清理。")),
        (@"\Windows\Temp", new("// CACHE & TEMP", "系统临时目录",
            "系统服务与安装程序产生的临时文件。",
            "正在被占用的文件会跳过，其余历史临时文件可安全清理。")),
        (@"\Windows\Prefetch", new("// CACHE & TEMP", "预读取缓存",
            "Windows 用于加速常用程序启动的预读取记录。",
            "体积较小且系统会自动维护，通常无需手动清理。")),
        (@"\ProgramData\Package Cache", new("// SYSTEM FOLDER", "安装包缓存",
            "Visual Studio、VC++ 运行库、.NET 等工具留下的本地安装源缓存，用于后续修复与卸载。",
            "不建议直接整目录删除，可通过对应安装器（如 Visual Studio Installer）卸载无用工作负载释放空间。")),
        (@"\ProgramData\Microsoft\Windows\WER", new("// SYSTEM DUMP", "Windows 错误报告",
            "应用程序崩溃时收集的错误报告与转储缓存。",
            "可安全清理，或在“系统 → 存储 → 临时文件”中一并清除。")),
        (@"\ProgramData\Microsoft\Search", new("// SYSTEM INDEX", "搜索索引数据",
            "存放 Windows Search 服务索引数据库（`Windows.edb`）及日志。",
            "如需瘦身请在“索引选项”中重建索引，不要直接手动删文件。")),
        (@"\ProgramData\NVIDIA Corporation\Downloader", new("// CACHE & TEMP", "NVIDIA 驱动下载缓存",
            "NVIDIA App / GeForce Experience 下载的历史驱动安装包。",
            "驱动安装完成后，其中的历史安装包目录可安全删除。")),
        (@"\Program Files\WindowsApps", new("// SYSTEM FOLDER", "应用商店程序目录",
            "存放所有 Microsoft Store / UWP 应用与内置系统应用的受保护安装目录。",
            "不要直接修改权限强删；请通过“设置 → 应用 → 已安装的应用”卸载不需要的软件。")),
        (@"\AppData\Local\Temp", new("// CACHE & TEMP", "用户临时目录",
            "当前用户运行各类软件与安装器时生成的临时文件，长期不清理易堆积数 GiB。",
            "历史临时文件通常可安全删除（当前被占用的文件会自动跳过）。")),
        (@"\AppData\Local\CrashDumps", new("// SYSTEM DUMP", "应用崩溃转储",
            "用户态程序崩溃时系统自动保存的 `.dmp` 内存转储文件。",
            "若无需调试对应程序崩溃，可直接安全删除。")),
        (@"\AppData\Local\D3DSCache", new("// CACHE & TEMP", "DirectX 着色器缓存",
            "Direct3D 编译后的 GPU 着色器缓存，用于减少游戏与图形软件加载卡顿。",
            "可安全清理，清理后下次运行对应程序会自动重新编译生成。")),
        (@"\AppData\Local\NVIDIA\DXCache", new("// CACHE & TEMP", "NVIDIA 着色器缓存",
            "NVIDIA 驱动保存的 DirectX 着色器编译缓存。",
            "可安全清理，下次进入游戏时会按需重建。")),
        (@"\AppData\Local\NVIDIA\GLCache", new("// CACHE & TEMP", "NVIDIA OpenGL 缓存",
            "NVIDIA 驱动保存的 OpenGL / Vulkan 着色器缓存。",
            "可安全清理，下次运行对应应用时会按需重建。")),
        (@"\AppData\Local\AMD\DxCache", new("// CACHE & TEMP", "AMD 着色器缓存",
            "AMD 驱动保存的 DirectX 着色器编译缓存。",
            "可安全清理，下次运行游戏时会按需重建。")),
        (@"\AppData\Local\Microsoft\Windows\Explorer", new("// CACHE & TEMP", "缩略图与图标缓存",
            "资源管理器缓存的缩略图（`thumbcache_*.db`）与图标数据库。",
            "可通过系统“磁盘清理 → 缩略图”安全清理，系统会按需重建。")),
        (@"\AppData\Local\pip", new("// DEV CACHE", "Python pip 缓存",
            "Python `pip` 下载的 wheel 与源码包缓存。",
            "可执行 `pip cache purge` 或直接删除 `cache` 目录安全释放空间。")),
        (@"\AppData\Local\uv", new("// DEV CACHE", "uv 包缓存",
            "Python `uv` 工具缓存的包与虚拟环境硬链接源。",
            "可执行 `uv cache clean` 安全清理未被引用的缓存。")),
        (@"\.nuget\packages", new("// DEV CACHE", "NuGet 全局包缓存",
            ".NET 项目还原时缓存的 NuGet 依赖包。",
            "可执行 `dotnet nuget locals all --clear` 清理，之后构建项目时按需重新拉取。")),
        (@"\.cargo\registry", new("// DEV CACHE", "Cargo 依赖缓存",
            "Rust Cargo 下载的 crate 源码与索引缓存。",
            "可安全删除其中的 `cache` / `src` 目录，下次编译 Rust 项目时会自动重新拉取。")),
        (@"\.gradle\caches", new("// DEV CACHE", "Gradle 构建缓存",
            "Java / Android Gradle 下载的依赖与构建产物缓存，常占用数 GiB。",
            "历史版本缓存可安全清理，下次构建会自动重新下载所需依赖。")),
        (@"\.m2\repository", new("// DEV CACHE", "Maven 本地仓库",
            "Java Maven 缓存的依赖 JAR 包仓库。",
            "不再使用的旧依赖可清理，下次构建会按需重新下载。")),
        (@"\AppData\Local\npm-cache", new("// DEV CACHE", "npm 包缓存",
            "Node.js `npm` 下载的依赖包缓存。",
            "可执行 `npm cache clean --force` 安全清理。")),
        (@"\.cache\huggingface", new("// AI CACHE", "Hugging Face 模型缓存",
            "本地下载的 Hugging Face 预训练模型权重与数据集缓存，常占数十 GiB。",
            "可删除不再使用的模型子目录以快速释放大量空间。")),
        (@"\.cache\torch", new("// AI CACHE", "PyTorch 模型缓存",
            "PyTorch Hub / torchvision 下载的预训练权重缓存。",
            "可安全删除不再需要的权重文件，使用时会自动重新下载。")),
        (@"\.ollama\models", new("// AI CACHE", "Ollama 本地模型",
            "Ollama 拉取的本地大语言模型权重文件（blobs）。",
            "建议通过 `ollama rm <model>` 移除不需要的模型，避免直接误删 manifests。")),
        (@"\steamapps\shadercache", new("// CACHE & TEMP", "Steam 着色器缓存",
            "Steam 预下载与编译的游戏着色器缓存。",
            "可在 Steam 设置中关闭或清理，或在卸载游戏后删除对应 AppID 目录。")),
        (@"\steamapps\downloading", new("// CACHE & TEMP", "Steam 下载临时区",
            "Steam 正在下载或未完成的更新临时文件。",
            "若 Steam 当前没有下载任务，残留子目录通常可安全清理。"))
    ];

    private static readonly Dictionary<string, SystemItemInfo> ExactFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System Volume Information"] = new("// SYSTEM FOLDER", "卷影与系统还原",
            "Windows 受保护系统目录，存放卷影副本（VSS）、系统还原点、文件历史与磁盘索引元数据。",
            "严禁强制删除；如需释放空间，请使用“系统保护 → 配置”或管理员命令 `vssadmin delete shadows` 调整还原点配额。"),
        ["$Recycle.Bin"] = new("// SYSTEM FOLDER", "回收站",
            "当前磁盘分区所有用户已删除但尚未清空的回收站文件容器。",
            "请通过桌面“清空回收站”释放空间，不要直接强删此系统目录。"),
        ["Windows.old"] = new("// SYSTEM BACKUP", "旧版 Windows 备份",
            "系统大版本升级后保留的上一版 Windows 备份，用于在 10 天内回退系统，常占 10 ~ 30 GiB。",
            "确认不再需要回退旧版系统后，可通过“设置 → 系统 → 存储 → 临时文件 → 以前的 Windows 安装”安全彻底清除。"),
        ["$WINDOWS.~BT"] = new("// SYSTEM BACKUP", "系统升级临时目录",
            "Windows 功能更新或升级过程中生成的临时安装目录。",
            "升级完成后若未自动清除，可通过“磁盘清理 → 清理系统文件”安全移除。"),
        ["$WINDOWS.~WS"] = new("// SYSTEM BACKUP", "系统升级介质缓存",
            "Windows 更新助手或媒体创建工具生成的临时安装源目录。",
            "确认升级已完成后可安全清理。"),
        ["Recovery"] = new("// SYSTEM FOLDER", "Windows 恢复环境",
            "存放 WinRE 恢复镜像与启动修复所需的系统文件。",
            "受系统保护，切勿删除，否则将失去系统故障恢复能力。"),
        ["MSOCache"] = new("// SYSTEM FOLDER", "Office 安装源缓存",
            "旧版 Microsoft Office 保留的本地安装源文件，用于修复与增减组件。",
            "如需清理请通过系统“磁盘清理”移除，避免影响 Office 维护。"),
        ["node_modules"] = new("// DEV DEPENDENCY", "Node.js 依赖目录",
            "前端 / Node.js 项目的本地第三方依赖包目录，通常包含大量碎小文件。",
            "项目暂不使用时可直接删除，后续在项目目录运行 `npm/pnpm/yarn install` 即可完整还原。")
    };

    public static SystemItemInfo? Match(DiskNode node, string fullPath)
    {
        if (node.IsSynthetic) return null;

        if (!node.IsDirectory)
        {
            if (ExactFiles.TryGetValue(node.Name, out var exactFile)) return exactFile;
            if (node.Name.StartsWith("$UsnJrnl", StringComparison.OrdinalIgnoreCase))
                return new("// SYSTEM METADATA", "NTFS 变更日志",
                    "$UsnJrnl 是 NTFS 变更日志，用于记录卷上文件与目录的增删改历史，供搜索索引与备份工具追踪变动。",
                    "文件系统核心元数据，受系统保护且无法删除。");
            if (node.IsMetadata)
                return new("// SYSTEM METADATA", "NTFS 元数据",
                    "NTFS 文件系统内部保留的隐藏元数据文件，用于维护卷结构与索引一致性。",
                    "受文件系统保护，无法删除。");
            if (node.Name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) && node.Name.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
                return new("// CACHE & TEMP", "缩略图缓存",
                    "Windows 资源管理器生成的图片与视频缩略图缓存数据库。",
                    "可通过系统“磁盘清理 → 缩略图”安全清理，系统会按需重建。");
            var ext = Path.GetExtension(node.Name);
            if (ext.Equals(".vhdx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".vhd", StringComparison.OrdinalIgnoreCase))
                return new("// VIRTUALIZATION", "虚拟硬盘镜像",
                    "Hyper-V、WSL2 或 Windows 备份使用的虚拟硬盘文件，动态扩展后通常不会自动收缩。",
                    "删除前请确认对应的虚拟机、WSL 发行版或备份已不再需要。");
            if (ext.Equals(".vmdk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".vdi", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".qcow2", StringComparison.OrdinalIgnoreCase))
                return new("// VIRTUALIZATION", "虚拟机磁盘镜像",
                    "VMware、VirtualBox 或 QEMU 虚拟机使用的虚拟磁盘文件，通常占用数十 GiB。",
                    "删除前请确认对应虚拟机不再需要，或优先在虚拟机软件内执行磁盘压缩/移除。");
            if (ext.Equals(".dmp", StringComparison.OrdinalIgnoreCase))
                return new("// SYSTEM DUMP", "崩溃转储文件",
                    "系统或应用程序崩溃时生成的内存转储文件，供开发者定位故障。",
                    "若无需分析对应崩溃问题，通常可安全删除。");
            if (node.Name.Contains("{3808876b-c176-4e48-b7ae-04046e6cc752}", StringComparison.OrdinalIgnoreCase))
                return new("// SYSTEM FILE", "卷影副本数据",
                    "Windows 卷影复制服务（VSS）保存的系统还原点或历史版本快照数据文件，常占数十 GiB。",
                    "严禁手动删除；请通过“系统保护 → 配置”或管理员命令 `vssadmin delete shadows` / `vssadmin resize shadowstorage` 安全管理空间。");
        }

        var direct = MatchFolderPath(fullPath, node.Name);
        if (direct is not null) return direct;

        var inherited = MatchAncestorFolder(fullPath);
        if (inherited is not null) return inherited;

        if (node.IsMetadata)
            return new("// SYSTEM METADATA", node.IsDirectory ? "NTFS 元数据目录" : "NTFS 元数据",
                "NTFS 文件系统内部保留的扩展元数据。",
                "受文件系统保护，无法删除。");
        return null;
    }

    private static SystemItemInfo? MatchFolderPath(string fullPath, string folderName)
    {
        var normalized = fullPath.TrimEnd('\\', '/');
        foreach (var (suffix, info) in PathRules)
        {
            if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return info;
        }
        return ExactFolders.TryGetValue(folderName, out var exactFolder) ? exactFolder : null;
    }

    private static SystemItemInfo? MatchAncestorFolder(string fullPath)
    {
        var cursor = Path.GetDirectoryName(fullPath.TrimEnd('\\', '/'));
        for (var depth = 0; depth < 16 && !string.IsNullOrEmpty(cursor); depth++)
        {
            var name = Path.GetFileName(cursor);
            if (!string.IsNullOrEmpty(name))
            {
                var matched = MatchFolderPath(cursor, name);
                if (matched is not null) return matched with { InheritedFrom = name };
            }
            var next = Path.GetDirectoryName(cursor);
            if (string.Equals(next, cursor, StringComparison.OrdinalIgnoreCase)) break;
            cursor = next;
        }
        return null;
    }
}
