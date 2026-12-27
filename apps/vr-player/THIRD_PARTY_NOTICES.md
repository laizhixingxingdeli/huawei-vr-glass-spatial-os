# Third-Party Notices & Open-Source Attribution (`vr-player`)

本项目在研发过程中遵循“先评估复用、再深度适配”的原则，参考并移植了以下开源项目的核心算法与交互思路：

---

## 1. `kasper93/mpv360`

- **Source**: https://github.com/kasper93/mpv360
- **License**: MIT License
- **Usage**: `Assets/_App/Resources/Shaders/HvrVrVideoProjection.shader` 中的 360° 等距柱状投影、180° 半球投影与 180° 双鱼眼映射方程移植并适配自 `mpv360/shaders/mpv360.glsl`（原始参考归档于工作区 `references/mpv360/`）。

```text
MIT License

Copyright (c) 2025 Kacper Michajłow

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

---

## 2. `Hadard753/unity-player`（架构与交互模式评估参考）

- **Source**: https://github.com/Hadard753/unity-player
- **Note**: 该仓库基于 Unity 5.6 且包含无主仓许可证声明的脚本及 LGPL 协议的 `EasyMovieTexture` / `FFmpeg` 二进制插件。本项目**未复制其任何源代码文件或二进制依赖**，仅在架构评审中参考了其内壁球面渲染 (`Cull Front`)、进度条拖拽防回弹状态分离以及视频生命周期事件回调的设计思路，并全部基于 Unity 2022.3/6 + OpenXR Single Pass Instanced 重新 clean-room 实现。
