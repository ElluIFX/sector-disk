<p align="center">
  <img src="docs/icon.png" width="128" height="128" alt="SECTOR">
</p>

<h1 align="center"><b>SECTOR</b></h1>

<p align="center"><b>快速、直观的 Windows 原生磁盘空间可视化与清理工具</b></p>

<p align="center">
  <a href="https://github.com/ElluIFX/sector-disk/releases">下载</a>
  ·
  <a href="https://github.com/ElluIFX/sector-disk/issues">反馈问题</a>
  ·
  <a href="LICENSE">GPL-3.0</a>
</p>

---

<p align="center">
磁盘爆满时，找出占空间的大文件不应等待漫长扫描，也不应面对密密麻麻的目录列表
</p>

<p align="center">
SECTOR 直接读取 NTFS 主文件表，数秒内将整块磁盘映射为层次分明的空间图，让每一份占用都一目了然
</p>

<p align="center">
从定位、甄别到后台清理一气呵成，<b>让磁盘整理变得轻快而可靠</b>
</p>

<p align="center">
  <img src="docs/screenshot.png" alt="SECTOR 主界面" style="max-width: 92%; border-radius: 8px;">
</p>

## 软件特色

- **MFT 极速扫描**：管理员权限下直接读取 NTFS 主文件表（`$MFT`），数百万文件可在数秒内完成全盘统计；普通目录与非 NTFS 分区自动切换多线程目录扫描并实时呈现进度
- **流畅的空间钻入体验**：双击或滚轮即可平滑钻入任意文件夹，清晰承接前后视图的位置关系；支持 `Ctrl + 滚轮` 实时增减显示层级，仅刷新变化层级，画面稳定无闪烁
- **独立后台清理，绝不阻塞**：删除操作由独立后台进程接管，支持连续提交多个清理任务，关闭主窗口后删除任务仍会在后台继续完成；内置就近弹出的确认浮层，减少鼠标移动
- **常见系统大文件内置说明**：收录 50 余类 Windows 核心系统文件、NTFS 元数据、卷影副本、虚拟磁盘与开发/AI 缓存说明，并支持按目录自动继承，帮你快速判断哪些能删、该怎么安全清理
- **实时监视变化**：结合 USN 日志与文件系统监视，外部增删改操作会自动增量同步到当前视图，无需反复重扫
- **灵活筛选与多维洞察**：支持名称、通配符、体积阈值与正则表达式筛选；右侧面板提供当前目录、最大文件、文件类型分布及聚合小文件专属列表
- **快照与导出**：支持保存和重新打开 `.sector` 分析快照，或将当前视图导出为高清 PNG 图像与 CSV 目录清单
- **单文件免安装**：内置 8 套深色工业风配色、悬停动画模式与小文件聚合阈值调节，单个绿色可执行文件开箱即用

<p align="center">
  <img src="docs/screenshot-guide.png" alt="SECTOR 系统文件说明" style="max-width: 92%; border-radius: 8px;">
</p>

## 使用

从 [Releases](https://github.com/ElluIFX/sector-disk/releases) 下载 `Sector.exe`（或压缩包解压）即可直接运行，无需安装额外运行时。

选择磁盘或任意文件夹后点击 **开始分析**；扫描 NTFS 卷根目录时程序会自动请求管理员权限以启用 MFT 加速。

## 开源

遵循 [GNU General Public License v3.0](LICENSE) 开源。功能建议与问题反馈请提交至 [Issues](https://github.com/ElluIFX/sector-disk/issues)。
