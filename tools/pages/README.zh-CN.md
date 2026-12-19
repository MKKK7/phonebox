# PhoneBox 中文演示

演示使用 PhoneBox 正式面板和布局编辑器，数据由 `demo.js` 模拟，无需安装 Android 应用或启动电脑代理程序。介绍页为中文，演示配置默认选择简体中文，模板页名和默认快捷键也使用中文。歌曲名、项目名等示例内容保留其原名。

## 本地打开

在 `phonebox` 仓库目录运行：

```powershell
python -I tools/demo-server.py 8790
```

保持终端运行，然后访问：

- 介绍页：http://127.0.0.1:8790/
- 完整面板：http://127.0.0.1:8790/panel/
- 布局编辑器：http://127.0.0.1:8790/settings/#pages

按 Ctrl+C 关闭服务。端口被占用时可将命令中的 `8790` 改为其他空闲端口，并同步修改访问地址。

`tools/pages/index.html` 是入口模板，不能直接作为完整演示打开。它引用的 `panel/`、`settings/`、组件目录和模拟接口需要由演示服务组装；双击模板会显示启动说明。

布局与设置保存在当前站点的浏览器存储中。编辑器保存后，打开的面板会同步更新。已有演示配置未设置语言时，会补为简体中文，仅翻译仍使用默认名称的模板页和快捷键，保留布局与自定义名称；已明确选择的语言保持原值。

## 静态站点

也可先生成静态文件，再提供本地 HTTP 服务。以下输出目录为可重新生成的演示产物，构建会替换其内容：

```powershell
python -I tools/pages/build.py .ui-site/chinese-demo
python -I -m http.server 8790 --bind 127.0.0.1 --directory .ui-site/chinese-demo
```

生成站点支持翻页、模拟通知、权限卡片和布局编辑；通过外部请求推送事件的功能需要使用前面的 `tools/demo-server.py`。
