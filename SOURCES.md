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

- 导入单个对象或数组，最大 4 MB。通过 bookSourceGroup 分组。检测仅验证首页访问，不代表所有规则可用。
- 支持同站 HTTPS GET 的静态 HTML，用 AngleSharp 解析 CSS 选择器。仅取第一页，每源最多 60 条结果，4 个请求并发。发现使用名称与链接的文本格式，优先 ruleExplore，缺省回退到搜索规则。
- 可省略 ruleBookInfo.tocUrl，此时从详情页解析目录。目录上限 10000 章。内容读取首个匹配节点的分段文本。
- 搜索或目录字段可附加 @js:result.trim()、@js:result.toLowerCase()、@js:result.toUpperCase() 或 @js:decodeURIComponent(result)。JavaScriptCore 运行内置表达式，导入的脚本文本不会被直接执行。
- 不支持任意 Java 及 JavaScript 扩展、跨站请求、重定向、验证码、登录、Cookie、POST、JSONPath、XPath 或付费内容访问。外部站点可看到本次搜索关键词，请只保留可信来源。