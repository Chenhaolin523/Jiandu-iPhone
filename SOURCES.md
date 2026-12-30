# 书源兼容范围

从「发现 → 管理书源」新建或导入。只使用你有权访问的站点。下方使用保留的示例域名，便于检查编辑和导入，不会提供真实图书内容。

```json
{
  "bookSourceUrl": "https://books.invalid",
  "bookSourceName": "示例书库",
  "bookSourceGroup": "测试",
  "searchUrl": "/search?q={{key}}&page={{page}}",
  "exploreUrl": "分类::/categories&&排行榜::/top&&推荐::/recommend",
  "ruleSearch": {
    "bookList": "@css:.book",
    "name": "a@text",
    "author": ".author@text",
    "bookUrl": "a@href"
  },
  "ruleBookInfo": { "tocUrl": "a.contents@href" },
  "ruleToc": {
    "chapterList": "li.chapter",
    "chapterName": "a@text",
    "chapterUrl": "a@href"
  },
  "ruleContent": { "content": "#body@text" }
}
```

## 导入和导出

在「发现 → 管理书源 → 导入书源」选择单个 JSON 对象、对象数组或 Android 阅读备份 ZIP。ZIP 只读取名为 bookSource.json 或 bookSources.json 的唯一文件。书源数据上限 16 MB，最多 5000 条。不会恢复其他 Android 数据。

导入检查在本机完成。每条须包含非空的 bookSourceUrl 和 bookSourceName，bookSourceGroup 用于分组。文件内同网址保留第一条。本机已存在的书源可跳过或确认覆盖。选择「取消导入」不写入数据库。停用、非文字、明文 HTTP、缺少必要规则以及已识别的独立脚本或 XPath 主规则会标记为「仅保存」。导入本身不访问站点。

「导出全部书源」写出 JSON 数组，保留原字段、嵌套规则和未知数据。启停时只改对应开关。旧版字段在执行时映射，导出仍是原格式。导出文件可能包含敏感请求头和脚本，请保存在私人目录。已验证在 ReadBox 内往返导入，尚未在 Android 实机回导。

## 规则对照

以 [Legado da17bb2](https://github.com/gedoor/legado/tree/da17bb2bed44f30b12a524c2457e32a20b16fa41) 为对照版本。核对了 [数据模型](https://github.com/gedoor/legado/blob/da17bb2/app/src/main/java/io/legado/app/data/entities/BookSource.kt)、[旧版转换](https://github.com/gedoor/legado/blob/da17bb2/app/src/main/java/io/legado/app/help/storage/ImportOldData.kt)、[选择器](https://github.com/gedoor/legado/blob/da17bb2/app/src/main/java/io/legado/app/model/analyzeRule/AnalyzeByJSoup.kt) 和 [规则解释器](https://github.com/gedoor/legado/blob/da17bb2/app/src/main/java/io/legado/app/model/analyzeRule/AnalyzeRule.kt)。

| 项目 | iPhone 当前支持 | 范围限制 |
|---|---|---|
| 字段 | 3.0 嵌套对象、字符串子规则，部分 2.0 平铺字段 | 旧版常用搜索、发现、目录、正文和替换字段按需转换 |
| 请求 | 同站 HTTPS GET 和搜索表单 POST，{{key}}、{{page}} 和简单页码加减，支持相对网址 | 最多跟随 5 次同站 HTTPS 跳转（允许 www 别名），无登录、Cookie、自定义请求头、验证码或动态网页 |
| 搜索与发现 | 每个书源首屏最多 60 条，最多 16 个并发。支持 名称::网址、换行、&& 以及 title/url 数组 | 发现没有独立列表时回退到搜索；多书源搜索会把关键词发送给参与搜索的站点 |
| HTML | AngleSharp CSS、class.、tag.、id.、text.、children、@ 链式取值、正负下标 | 与 JSoup 的伪类、文本空格、多节点取值、HTML 清理等仍有差别 |
| 组合 | 支持基础的 &#124;&#124; 回退、&& 合并、%% 交替、## 正则替换、目录倒序 | 暂不支持完整嵌套运算、任意变量或 Java 正则全部语义 |
| JSON | 字段路径、数组索引、负下标和 [*] | 不支持复杂 JSONPath 过滤器、递归查询和 XPath |
| 目录和正文 | tocUrl 可缺省，支持 nextTocUrl、nextContentUrl 单链接翻页，正文分段和 replaceRegex | 目录最多 120 页，章节最多 12 页，目录上限 10000 章 |
| 脚本 | JavaScriptCore 只运行内置的 result.trim()、result.toLowerCase()、result.toUpperCase()、decodeURIComponent(result) 字段转换 | 不执行导入的任意 JavaScript、Java 扩展或 WebView 脚本 |

「规则待实测」和「需核对」是静态检查结果。进入具体书源后可以检测首页和验证搜索，再任选一本已获授权的书核对目录、首章与后续章节。首页可访问只说明连接成功。

## Windows 离线核对

在工程根目录运行以下命令，把路径换成自己的导出文件。只做本地检查，不输出书源网址或原始规则。

```powershell
dotnet run --project Checks -- --inspect "D:\书源\bookSource.json"
```

[原版随附样本](https://github.com/gedoor/legado/blob/da17bb2/app/src/main/assets/defaultData/bookSources.json) 只有一个音频书源。实测可保存并原样导出。文字源规则使用本地构造的 HTML 和 JSON 响应验证，尚无真实站点通过率数据。
