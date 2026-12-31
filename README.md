# LocVison 1.1.1

LocVison 是一套 Windows x64 工业视觉软件，使用 C#、WPF 与 OpenCV。可以先用离线图片调试定位、测量、缺陷判定和追溯，再按需要连接相机或 PLC。

- [操作指南](src/ZhongHao.Vision/Help/workflow.html) 介绍图片批量检测、点位画区、标定、位置跟随、变量、报文和存图。下载后用浏览器打开。
- [工具参数速查](src/ZhongHao.Vision/Help/tools.html) 覆盖 31 个相机工具和 177 个流程工具。支持按名称、参数、输出字段搜索。

## 运行 Windows 版

1. 准备 Windows x64、.NET 8 桌面运行时 x64 和 Visual C++ 2015–2022 x64 运行库。使用实机时，另行安装对应厂商的驱动与 SDK。
2. 完整解压到可写目录，打开 `LocVison.exe`。程序需要同目录的 DLL、Assets、Help 和 ThirdParty 文件。
3. 进入「相机配置」，选中离线相机，点击「演示图」或导入待检图片。新建相机默认启用「固定位置检测」，检测流程中的「主体计数」使用目标计数工具。换用自己的图像时，先调整 ROI、灰度、面积和期望数量。
4. 点击图片检测单张，或点「全部运行」检查整批。选中记录可回看结果。选中工具可查看处理图或对应标记。按 F1 查看帮助。

## 建立自己的项目

- 先创建独立配方。多个工位分别设定相机来源，验证 OK、NG、未检三条路径。接入现场前先关闭自动输出，用测试数据核对握手、时序和判定。
- 工件会移动时，在「模板与通道」导入底图并训练。模型和底图分别保存为 `.ocvmodel` 和 `.png`。后续工具按需选择定位结果。相机交换使用本版本导出的 `.zhcamera`。
- 「点位参数表」可创建规则文件。画区时每个点位单独保存一个 `.roi.json`。默认路径为数据目录下的 `PointInspection`。请按实际工艺设置参数，确认标定和重复性后再投产。
- 发行包没有预置生产配方、工件模板、厂商 SDK、设备地址或追溯记录。文字识别资源随程序提供。自定义 ONNX 检测、外部 AI 适配器、脚本工具需要自备相应模型或运行环境。
- 在解决方案目录下构建的程序默认使用解决方案旁的 `Data`。独立运行时默认使用程序旁的 `Data`。也可执行 `.\LocVison.exe --data-root "D:\VisionData\Trial"` 指定独立数据目录。请先备份并单独保管生产数据。

## 构建

在 Windows 安装 .NET 8 SDK 和桌面开发组件。在解决方案根目录打开 PowerShell，首次构建需能从 NuGet 还原依赖。

```powershell
dotnet build .\LocVison.sln -c Release -p:Platform=x64
dotnet publish .\src\ZhongHao.Vision\ZhongHao.Vision.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false -o .\artifacts\win-x64
```

发布结果位于 `artifacts\win-x64`。若启动时提示无法载入本机库，请检查系统和运行库的位数，以及解压目录中的 `OpenCvSharpExtern.dll`、`onnxruntime.dll` 是否齐全。

## 反馈与贡献

可通过 Issue 提交复现步骤、期望行为、实际结果和脱敏的测试图片。修改源码后，请在自己的分支完成构建和离线验证，再发起 Pull Request。请说明改动范围、验证方法和已知限制，由维护者评审后决定是否合并。请勿提交真实配方、现场照片、设备凭据或运行记录。

## 许可与署名

项目自有代码采用 [MIT 许可](LICENSE)。第三方组件、模型和字体资料分别保留各自的许可和来源，详见 [组件清单](src/ZhongHao.Vision/ThirdParty/Libraries.txt) 与 [OCR 资源说明](src/ZhongHao.Vision/Assets/Ocr/SOURCES.txt)。
