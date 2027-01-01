using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Nexus.Memory;

/// <summary>导出到网页星图的轻量记录（不含运行时字段，正文只带一段摘录）。</summary>
public sealed class StarMapRecordSeed
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string Kind { get; set; } = "summary";
    public string Scope { get; set; } = "main";
    public string Stage { get; set; } = "detail";
    public string Mood { get; set; } = "";
    public int Level { get; set; } = 1;
    public int Importance { get; set; }
    public int Access { get; set; }
    public int Mention { get; set; }
    public double Weight { get; set; } = 1;
    public bool Pinned { get; set; }
    public bool Archived { get; set; }
    public bool Refuted { get; set; }
    public DateTime Time { get; set; }
    public List<string> Tags { get; set; } = new();
    public List<string> Entities { get; set; } = new();
}

/// <summary>
/// 自包含网页星图。数据在生成时内嵌，浏览器直接打开即可：
/// 记忆卡是星，标签/实体是星座锚点；连线只来自真实共现，不随机连边。
/// </summary>
public static class NexusStarMap
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string BuildHtml(string characterName, IReadOnlyList<StarMapRecordSeed> records,
        IReadOnlyList<NexusFact> facts, IReadOnlyList<NexusPersonCard> people, string focusId = "")
    {
        var payload = new
        {
            character = string.IsNullOrWhiteSpace(characterName) ? "未命名角色" : characterName,
            generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            records = records.Select(r => new
            {
                id = r.Id,
                title = string.IsNullOrWhiteSpace(r.Title) ? "(无标题)" : r.Title,
                summary = r.Summary ?? "",
                excerpt = r.Excerpt ?? "",
                kind = r.Kind ?? "",
                scope = string.IsNullOrWhiteSpace(r.Scope) ? "main" : r.Scope,
                stage = r.Stage ?? "detail",
                mood = r.Mood ?? "",
                level = r.Level,
                importance = r.Importance <= 0 ? Math.Max(1, r.Level) : Math.Min(5, r.Importance),
                access = r.Access,
                mention = r.Mention,
                weight = Math.Round(r.Weight, 3),
                pinned = r.Pinned,
                archived = r.Archived,
                refuted = r.Refuted,
                time = (r.Time == default ? DateTime.Now : r.Time).ToString("yyyy-MM-dd HH:mm"),
                tags = r.Tags ?? new List<string>(),
                entities = r.Entities ?? new List<string>()
            }).ToList(),
            facts = facts.Where(f => f != null && !string.Equals(f.Status, "archived", StringComparison.OrdinalIgnoreCase))
                .Take(3000)
                .Select(f => new
                {
                    id = f.Id,
                    subject = f.Subject ?? "",
                    attribute = f.Attribute ?? "",
                    value = f.Value ?? "",
                    category = f.Category ?? "",
                    status = f.Status ?? "",
                    confidence = Math.Round(f.Confidence, 2),
                    sourceRecordId = f.SourceRecordId ?? "",
                    evidence = f.Evidence ?? "",
                    updatedAt = (f.UpdatedAt == default ? f.CreatedAt : f.UpdatedAt).ToString("yyyy-MM-dd")
                }).ToList(),
            people = people.Where(p => p != null).Take(120).Select(p => new
            {
                name = p.Name ?? "",
                display = string.IsNullOrWhiteSpace(p.DisplayName) ? (p.Name ?? "") : p.DisplayName,
                type = p.Type ?? "nickname",
                typeLabel = p.TypeLabel ?? "昵称",
                scope = p.Scope ?? "main",
                summary = p.Summary ?? "",
                count = p.Count,
                importance = p.Importance,
                pinned = p.Pinned,
                core = p.Core,
                aliases = p.Aliases ?? new List<string>()
            }).ToList()
        };

        string json = JsonSerializer.Serialize(payload, JsonOptions).Replace("</", "<\\/");
        string focusJson = JsonSerializer.Serialize(focusId ?? "", JsonOptions).Replace("</", "<\\/");
        return Html.Replace("/*__DATA__*/null", json).Replace("/*__FOCUS__*/\"\"", focusJson);
    }

    const string Html = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>星河 · 记忆星图</title>
<style>
:root{
  --bg:#05070f; --panel:rgba(10,16,30,.72); --panel-2:rgba(13,21,38,.88);
  --line:rgba(148,163,184,.16); --text:#e2e8f0; --muted:#8fa3bb; --dim:#5b6b80;
  --l1:#7dd3fc; --l2:#67e8f9; --l3:#a78bfa; --l4:#f472b6; --l5:#fbbf24;
  --ok:#34d399; --warn:#fbbf24; --bad:#f87171;
}
*{box-sizing:border-box}
html,body{height:100%}
body{margin:0;background:var(--bg);color:var(--text);overflow:hidden;
  font-family:-apple-system,BlinkMacSystemFont,"Segoe UI","PingFang SC","Microsoft YaHei",sans-serif;
  -webkit-font-smoothing:antialiased}
canvas{position:fixed;inset:0;width:100%;height:100%;display:block;cursor:grab}
canvas.dragging{cursor:grabbing}
.glass{background:var(--panel);border:1px solid var(--line);border-radius:18px;
  backdrop-filter:blur(14px);box-shadow:0 18px 50px rgba(0,0,0,.42),inset 0 1px 0 rgba(255,255,255,.05)}
#top{position:fixed;left:14px;right:14px;top:12px;z-index:20;display:flex;align-items:center;gap:16px;
  padding:10px 14px;flex-wrap:wrap}
.brand{display:flex;align-items:center;gap:11px;min-width:190px}
.logo{width:42px;height:42px;border-radius:14px;display:flex;align-items:center;justify-content:center;
  font-size:21px;color:#fff;background:linear-gradient(145deg,#6d28d9,#0ea5e9 55%,#22d3ee);
  box-shadow:0 8px 26px rgba(56,189,248,.34),inset 0 1px 0 rgba(255,255,255,.35)}
h1{font-size:19px;margin:0;letter-spacing:.06em;font-weight:850;
  background:linear-gradient(120deg,#e0f2fe,#c4b5fd 48%,#fbcfe8);-webkit-background-clip:text;background-clip:text;color:transparent}
.brand p{margin:2px 0 0;font-size:10px;letter-spacing:.24em;color:var(--dim);font-weight:700}
.stats{display:flex;gap:7px;flex-wrap:wrap;flex:1;min-width:200px}
.pill{display:inline-flex;align-items:center;gap:6px;font-size:11px;font-weight:700;color:#b9c7da;
  background:rgba(148,163,184,.09);border:1px solid rgba(148,163,184,.14);border-radius:999px;padding:5px 10px}
.pill b{color:#e8eef8;font-weight:850}
.pill i{width:6px;height:6px;border-radius:50%;background:var(--ok);box-shadow:0 0 8px var(--ok)}
.tools{display:flex;gap:7px;align-items:center;flex-wrap:wrap}
input#search{width:230px;background:rgba(5,10,20,.72);border:1px solid var(--line);color:var(--text);
  border-radius:11px;padding:8px 11px;font-size:12.5px;outline:none;font-family:inherit}
input#search:focus{border-color:rgba(56,189,248,.6);box-shadow:0 0 0 3px rgba(56,189,248,.12)}
button.tool{background:rgba(148,163,184,.10);border:1px solid var(--line);color:#cbd5e1;border-radius:10px;
  padding:7px 11px;font-size:11.5px;font-weight:750;cursor:pointer;font-family:inherit;transition:.15s}
button.tool:hover{background:rgba(148,163,184,.18);color:#fff}
button.tool.on{background:linear-gradient(135deg,rgba(14,165,233,.35),rgba(139,92,246,.35));
  border-color:rgba(125,211,252,.5);color:#fff;box-shadow:0 0 18px rgba(56,189,248,.18)}
#left{position:fixed;left:14px;top:80px;bottom:56px;width:318px;z-index:15;display:flex;flex-direction:column;
  overflow:hidden;transition:transform .25s}
#leftShow{position:fixed;left:14px;top:80px;z-index:19;display:none}
body.left-collapsed #left{transform:translateX(calc(-100% - 24px))}
body.left-collapsed #leftShow{display:inline-flex}
#right{position:fixed;right:14px;top:80px;bottom:56px;width:372px;z-index:16;display:flex;flex-direction:column;
  overflow:hidden;transform:translateX(calc(100% + 24px));transition:transform .25s}
#right.open{transform:none}
.panel-head{display:flex;align-items:center;gap:8px;padding:12px 14px 10px;border-bottom:1px solid var(--line);flex:0 0 auto}
.panel-head b{font-size:13px;letter-spacing:.04em}
.panel-head .muted{margin-left:auto;font-size:10.5px;color:var(--dim)}
.tabs{display:flex;gap:5px;padding:9px 12px 0}
.tab{border:0;background:transparent;color:var(--muted);font-size:12px;font-weight:800;padding:7px 10px;
  border-radius:8px;cursor:pointer;font-family:inherit}
.tab.on{background:rgba(56,189,248,.14);color:#e0f2fe}
.chips{display:flex;gap:5px;flex-wrap:wrap;padding:10px 12px 4px}
.chip{border:1px solid var(--line);background:rgba(148,163,184,.07);color:var(--muted);border-radius:999px;
  padding:3px 8px;font-size:10px;font-weight:800;cursor:pointer;font-family:inherit}
.chip.on{color:#06121f;border-color:transparent}
.chip.l1.on{background:var(--l1)}.chip.l2.on{background:var(--l2)}.chip.l3.on{background:var(--l3)}
.chip.l4.on{background:var(--l4)}.chip.l5.on{background:var(--l5)}
.chip.ghost.on{background:#e2e8f0;color:#0f172a}
.list{overflow:auto;padding:8px 10px 14px;flex:1}
.row{display:flex;gap:9px;align-items:flex-start;padding:8px 9px;border-radius:10px;cursor:pointer;
  border:1px solid transparent;transition:.12s}
.row:hover{background:rgba(148,163,184,.08);border-color:rgba(148,163,184,.12)}
.row.on{background:linear-gradient(90deg,rgba(56,189,248,.16),rgba(139,92,246,.10));border-color:rgba(125,211,252,.35)}
.dot{width:7px;height:7px;border-radius:50%;margin-top:6px;flex:0 0 7px;box-shadow:0 0 8px currentColor}
.row-main{min-width:0;flex:1}
.row-title{font-size:12px;font-weight:750;color:#dbe6f3;line-height:1.45;
  display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden;word-break:break-word}
.row-meta{font-size:9.5px;color:var(--dim);margin-top:3px;display:flex;gap:6px;flex-wrap:wrap}
.row-meta em{font-style:normal;color:#9fb3c8}
#legend{position:fixed;left:50%;bottom:12px;transform:translateX(-50%);z-index:18;display:flex;gap:14px;
  align-items:center;flex-wrap:wrap;justify-content:center;padding:8px 16px;font-size:10.5px;color:var(--muted)}
#legend span{display:inline-flex;align-items:center;gap:5px}
#legend i{width:7px;height:7px;border-radius:50%}
.detail-body{overflow:auto;padding:14px 16px 20px;flex:1}
.d-title{font-size:16px;font-weight:850;line-height:1.45;word-break:break-word;margin:2px 0 8px;color:#f1f5f9}
.badges{display:flex;gap:6px;flex-wrap:wrap;margin-bottom:12px}
.badge{font-size:10px;font-weight:800;border-radius:6px;padding:2px 7px;background:rgba(148,163,184,.12);color:#b9c7da}
.badge.l1{background:rgba(125,211,252,.16);color:var(--l1)}.badge.l2{background:rgba(103,232,249,.16);color:var(--l2)}
.badge.l3{background:rgba(167,139,250,.16);color:var(--l3)}.badge.l4{background:rgba(244,114,182,.16);color:var(--l4)}
.badge.l5{background:rgba(251,191,36,.16);color:var(--l5)}
.badge.warn{background:rgba(251,191,36,.14);color:var(--warn)}
.badge.bad{background:rgba(248,113,113,.14);color:var(--bad)}
.kv{font-size:10.5px;color:var(--dim);margin-bottom:10px;display:flex;gap:14px;flex-wrap:wrap}
.kv b{color:#c7d4e5;font-weight:700}
.block{margin:12px 0}
.block h4{margin:0 0 6px;font-size:10px;letter-spacing:.16em;color:#7c90aa;font-weight:850;text-transform:uppercase}
.block p{margin:0;font-size:12.5px;line-height:1.75;color:#cbd7e6;white-space:pre-wrap;word-break:break-word}
.tags{display:flex;gap:5px;flex-wrap:wrap}
.tag{font-size:10px;font-weight:700;color:#a9bad0;background:rgba(148,163,184,.10);border:1px solid rgba(148,163,184,.12);
  border-radius:999px;padding:2px 8px;cursor:pointer}
.tag:hover{color:#fff;border-color:rgba(125,211,252,.45)}
.mini{display:flex;flex-direction:column;gap:6px}
.mini-item{font-size:11.5px;color:#b9c7da;background:rgba(148,163,184,.055);border:1px solid rgba(148,163,184,.10);
  border-radius:9px;padding:7px 9px;cursor:pointer;line-height:1.5}
.mini-item:hover{border-color:rgba(125,211,252,.35);color:#fff}
.actions{display:flex;gap:7px;flex-wrap:wrap;margin-top:14px}
.action{border:1px solid var(--line);background:rgba(148,163,184,.10);color:#cbd5e1;border-radius:9px;
  padding:7px 11px;font-size:11.5px;font-weight:750;cursor:pointer;font-family:inherit}
.action:hover{background:rgba(148,163,184,.18);color:#fff}
.action.primary{background:linear-gradient(135deg,rgba(14,165,233,.40),rgba(139,92,246,.40));
  border-color:rgba(125,211,252,.45);color:#fff}
.empty{color:var(--dim);font-size:12px;padding:26px 10px;text-align:center;line-height:1.8}
#tip{position:fixed;z-index:40;pointer-events:none;max-width:310px;padding:7px 10px;border-radius:9px;
  background:rgba(6,11,22,.92);border:1px solid rgba(148,163,184,.22);font-size:11px;color:#dbe6f3;
  line-height:1.5;opacity:0;transform:translateY(6px);transition:opacity .12s,transform .12s;
  box-shadow:0 10px 30px rgba(0,0,0,.5)}
#tip.on{opacity:1;transform:none}
#tip b{display:block;font-size:11.5px;margin-bottom:2px;color:#fff}
#tip span{color:#8fa3bb}
#hint{position:fixed;right:18px;bottom:14px;z-index:14;font-size:10px;color:#4e5f75;text-align:right;line-height:1.6}
::-webkit-scrollbar{width:8px;height:8px}
::-webkit-scrollbar-thumb{background:rgba(148,163,184,.22);border-radius:99px}
::-webkit-scrollbar-track{background:transparent}
@media(max-width:980px){
  #left{width:290px}
  #right{width:min(92vw,372px)}
  #top{gap:10px}
  input#search{width:150px}
  #legend{gap:9px}
}
</style>
</head>
<body>
<canvas id="sky"></canvas>

<header id="top" class="glass">
  <div class="brand">
    <div class="logo">✦</div>
    <div>
      <h1>星河</h1>
      <p>MEMORY STAR MAP</p>
    </div>
  </div>
  <div class="stats" id="stats"></div>
  <div class="tools">
    <input id="search" placeholder="搜索标题 / 标签 / 实体 / 记忆号" autocomplete="off">
    <button class="tool on" data-mode="galaxy" id="modeGalaxy">星河</button>
    <button class="tool" data-mode="cluster" id="modeCluster">星座</button>
    <button class="tool on" id="toggleLinks">连线</button>
    <button class="tool on" id="toggleLabels">标签</button>
    <button class="tool" id="resetView">重置视角</button>
  </div>
</header>

<button class="tool" id="leftShow">☰ 星册</button>
<aside id="left" class="glass">
  <div class="panel-head">
    <b>星册</b>
    <span class="muted">点一条定位</span>
    <button class="tool" id="leftCollapse" style="margin-left:auto">收起</button>
  </div>
  <div class="tabs">
    <button class="tab on" data-tab="records" id="tabRecords">星册</button>
    <button class="tab" data-tab="topics" id="tabTopics">星座</button>
  </div>
  <div class="chips" id="layerChips">
    <button class="chip l1 on" data-layer="1">L1 萃取</button>
    <button class="chip l2 on" data-layer="2">L2 织卷</button>
    <button class="chip l3 on" data-layer="3">L3 沉淀</button>
    <button class="chip l4 on" data-layer="4">L4 铭刻</button>
    <button class="chip l5 on" data-layer="5">L5 心核</button>
    <button class="chip ghost" id="chipPinned">只看常驻</button>
    <button class="chip ghost" id="chipArchived">含归档</button>
  </div>
  <div class="list" id="list"></div>
</aside>

<aside id="right" class="glass">
  <div class="panel-head">
    <b id="detailTitle">星体详情</b>
    <span class="muted" id="detailId"></span>
    <button class="tool" id="closeDetail" style="margin-left:8px">关闭</button>
  </div>
  <div class="detail-body" id="detailBody">
    <div class="empty">点一颗星，或从左侧星册里选一条。</div>
  </div>
</aside>

<div id="legend" class="glass"></div>
<div id="tip"></div>
<div id="hint">拖拽旋转 · 滚轮缩放 · 空格暂停自转 · Esc 关闭详情</div>

<script>
const DATA = /*__DATA__*/null;
const FOCUS_ID = /*__FOCUS__*/"";

const $ = s => document.querySelector(s);
const canvas = $('#sky'), ctx = canvas.getContext('2d');
const LAYER_COLORS = {1:'#7dd3fc',2:'#67e8f9',3:'#a78bfa',4:'#f472b6',5:'#fbbf24'};
const LAYER_NAMES = {1:'萃取',2:'织卷',3:'沉淀',4:'铭刻',5:'心核'};
const TYPE_COLORS = {person:'#f472b6',group:'#fb923c',work:'#c084fc',tech:'#38bdf8',
  place:'#34d399',event:'#fbbf24',concept:'#94a3b8'};
const TYPE_NAMES = {person:'人物',group:'群体',work:'作品',tech:'技术',place:'地点',event:'事件',concept:'概念'};
const KIND_NAMES = {summary:'萃取',episode:'织卷',anchor:'沉淀',card:'铭刻',core:'心核',manual:'手记',
  constraint:'约定',study:'学习',rumination:'联想',fact:'事实'};

const STOP = new Set(['记忆','摘要','内容','对话','用户','助手','角色','自己','我们','你们','他们','她们',
  '今天','昨天','明天','现在','时候','一下','一些','没有','可以','觉得','感觉','知道','记得','记住',
  '不要','必须','一直','已经','还是','就是','因为','所以','如果','然后','但是','而且','这个','那个',
  '这样','那样','东西','事情','问题','地方','时间','方式','以及','关于','进行','出来','起来','一个',
  '什么','怎么','这么','那么','不是','不能','不会','还有','只有','只是','真的','比较','非常','特别',
  '生活层','事件','日常','记录','正文','参考','消息','备注','日程','回顾','夜间','白天','早上','晚上',
  '下午','大概','生活','状态','情况','部分','开始','结束','之后','之前','以后','以前','当时','目前',
  '这里','那里','哪里','其实','应该','需要','可能','应该','一样','有点','有些','不过','虽然','于是',
  '的话','方面','上面','下面','里面','外面','中间','知道','看到','听到','想到','说过','做完','完成',
  '自动摘要','本地','本地折叠','模型','生活层','日常','结案','验证通过','定稿','修复','里程碑']);

function hasCjk(s){ return /[\u4e00-\u9fff]/.test(s||''); }

const state = {
  records:[], facts:[], people:[], topics:[], topicMap:new Map(),
  selected:null, hovered:null, focusTopic:'',
  mode:'galaxy', showLinks:true, showLabels:true,
  layers:new Set([1,2,3,4,5]), onlyPinned:false, includeArchived:false,
  search:'', tab:'records', flashUntil:0, labelTopics:new Set(), heroIds:new Set()
};
const cam = {yaw:0.55, pitch:-0.50, zoom:0.98, dist:0, dragging:false, auto:true, lastX:0, lastY:0, moved:0};

function esc(s){return String(s==null?'':s).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));}
function hash(str){let h=2166136261;for(let i=0;i<str.length;i++){h^=str.charCodeAt(i);h=Math.imul(h,16777619);}return Math.abs(h);}
function clamp(v,a,b){return Math.max(a,Math.min(b,v));}
function pad(n){return n<10?'0'+n:''+n;}

function indexPeople(){
  const map=new Map();
  DATA.people.forEach(p=>{
    const names=[p.name,p.display,...(p.aliases||[])].filter(Boolean);
    names.forEach(n=>{ if(n.length>=2) map.set(String(n).toLowerCase(),p); });
  });
  return map;
}
const PEOPLE = indexPeople();

function cleanTerm(raw){
  let t=(raw||'').trim().replace(/^[#＃\[【(（〔\s]+|[\]】)）〕\s]+$/g,'');
  if(t.length<2||t.length>14) return '';
  if(/^[\d\W_]+$/.test(t)) return '';
  if(/K-\d|L\d\s*[·:：]|memory_(open|search)|id\s*=/i.test(t)) return '';
  if(/[<>{}[\]\\|=`^*_~]/.test(t)) return '';      // 代码片段不是星座
  if(/^\d+$/.test(t)) return '';
  if(STOP.has(t)) return '';
  const isPerson=PEOPLE.has(t.toLowerCase());
  if(!isPerson&&!hasCjk(t)) return '';               // 纯英文词先不进星座，除非是已知人物
  return t;
}
function cleanEntity(raw){
  const t=cleanTerm(raw);
  if(!t) return '';
  if(PEOPLE.has(t.toLowerCase())) return t;
  const cjk=(t.match(/[\u4e00-\u9fff]/g)||[]).length;
  if(cjk<3) return '';                                 // 两字碎片多半是分词噪声
  return t;
}
function classify(name){
  const p=PEOPLE.get(name.toLowerCase());
  if(p) return 'person';
  if(/群|公会|团队|小队|公司|频道|频道/i.test(name)) return 'group';
  if(/游戏|电影|动画|漫画|小说|作品|歌曲|音乐|剧集|番剧|绘画/i.test(name)) return 'work';
  if(/ai|模型|代码|算法|python|java|sql|mcp|插件|框架|程序|api|接口|数据库|向量|系统|工具|软件/i.test(name)) return 'tech';
  if(/城|市|省|村|镇|店|馆|园|学校|基地|车站|机场|公园|桥$/.test(name)) return 'place';
  if(/生日|纪念|旅行|会议|节日|活动|事件|约定|吵架|告白|约会|典礼|聚会/i.test(name)) return 'event';
  return 'concept';
}

function prepare(){
  state.records=(DATA.records||[]).map(r=>{
    const t=Date.parse((r.time||'').replace(' ','T'));
    return Object.assign({},r,{ts:isNaN(t)?Date.now():t});
  });
  state.facts=DATA.facts||[];
  state.people=DATA.people||[];

  const map=new Map();
  state.records.forEach(r=>{
    const terms=new Set();
    (r.tags||[]).forEach(x=>{const c=cleanTerm(x);if(c)terms.add(c);});
    (r.entities||[]).forEach(x=>{const c=cleanEntity(x);if(c)terms.add(c);});
    r.terms=[...terms];
    terms.forEach(name=>{
      let t=map.get(name);
      if(!t){t={name,count:0,records:[],type:classify(name),color:'',c:[0,0,0]};map.set(name,t);}
      t.count++; t.records.push(r);
    });
  });
  mergePersonTopics(map);

  let topics=[...map.values()].filter(t=>t.type==='person'||t.count>=2||t.records.some(r=>r.pinned||r.level>=4));
  topics.sort((a,b)=>(b.type==='person'?1:0)-(a.type==='person'?1:0)
    ||b.count-a.count||a.name.localeCompare(b.name,'zh'));
  topics=topics.slice(0,72);
  topics.forEach(t=>{t.color=TYPE_COLORS[t.type]||'#94a3b8';});
  state.topics=topics;
  state.topicMap=new Map(topics.map(t=>[t.name,t]));

  state.records.forEach(r=>{
    r.topicNames=(r.terms||[]).filter(n=>state.topicMap.has(n));
    r.topicNames.sort((a,b)=>(state.topicMap.get(b).count||0)-(state.topicMap.get(a).count||0));
    r.primary=r.topicNames[0]||'';
    r.near=[];
  });

  state.labelTopics=new Set();
  topics.slice(0,14).forEach(t=>state.labelTopics.add(t.name));
  topics.filter(t=>t.type==='person').slice(0,10).forEach(t=>state.labelTopics.add(t.name));
  state.heroIds=new Set(state.records.slice()
    .sort((a,b)=>(b.pinned?1:0)-(a.pinned?1:0)||b.level-a.level||b.importance-a.importance)
    .slice(0,8).map(r=>r.id));

  layout();
  buildLinks();
  buildStats();
  buildLegend();
  renderList();
}

function mergePersonTopics(map){
  state.people.forEach(p=>{
    if(p.type==='self') return;
    const trusted=p.type==='qq'||p.type==='group'||(p.count||0)>=3;
    if(!trusted) return;
    const names=[p.name,p.display,...(p.aliases||[])].filter(n=>n&&String(n).trim().length>=2);
    const key=String(p.display||p.name||'').trim();
    if(!names.length||!key||key.length>14||STOP.has(key)) return;
    const hit=state.records.filter(r=>{
      const hay=((r.title||'')+' '+(r.summary||'')+' '+(r.tags||[]).join(' ')+' '+(r.entities||[]).join(' ')).toLowerCase();
      return names.some(n=>hay.includes(String(n).toLowerCase()));
    });
    if(hit.length===0) return;
    let t=map.get(key);
    if(!t){t={name:key,count:0,records:[],type:'person',color:'',c:[0,0,0]};map.set(key,t);}
    t.type='person';
    hit.forEach(r=>{ if(!t.records.includes(r)){t.records.push(r);t.count++;} });
  });
}

function linkNear(a,b){
  if(a===b) return;
  if(a.near.length>=4&&b.near.length>=4) return;
  if(!a.near.includes(b)) a.near.push(b);
  if(!b.near.includes(a)) b.near.push(a);
}

function meanTime(list){
  if(!list.length) return Date.now();
  return list.reduce((s,r)=>s+(r.ts||0),0)/list.length;
}

function layout(){
  const persons=state.topics.filter(t=>t.type==='person');
  const rest=state.topics.filter(t=>t.type!=='person');
  if(state.mode==='galaxy'){
    const pn=Math.max(1,persons.length);
    persons.forEach((t,i)=>{
      const ang=(i/pn)*Math.PI*2;
      const rad=52+(i%3)*24;
      t.c=[Math.cos(ang)*rad,Math.sin(i*1.3)*12,Math.sin(ang)*rad];
    });
    rest.sort((a,b)=>meanTime(a.records)-meanTime(b.records)||b.count-a.count);
    const rn=Math.max(1,rest.length);
    rest.forEach((t,i)=>{
      const ang=(i/rn)*Math.PI*3.2+0.7;
      const rad=145+235*(i/rn);
      t.c=[Math.cos(ang)*rad,Math.sin(i*1.9)*30,Math.sin(ang)*rad];
    });
  }else{
    const order=['person','group','work','tech','place','event','concept'];
    state.topics.sort((a,b)=>order.indexOf(a.type)-order.indexOf(b.type)||b.count-a.count);
    const n=Math.max(1,state.topics.length);
    state.topics.forEach((t,i)=>{
      const ring=t.type==='person'?0:1;
      const ang=(i/n)*Math.PI*2;
      const rad=ring===0?70:130+330*Math.sqrt((i+1)/n);
      t.c=[Math.cos(ang)*rad,ring===0?Math.sin(i*2)*10:Math.sin(i*2.1)*16,Math.sin(ang)*rad];
    });
  }
  const times=state.records.map(r=>r.ts).filter(x=>x>0);
  const tmin=times.length?Math.min(...times):0;
  const tmax=times.length?Math.max(...times):1;
  state.records.forEach(r=>{
    const t=state.topicMap.get(r.primary);
    const seed=hash(r.id||r.title||'x');
    const a=(seed%360)/360*Math.PI*2;
    const ySeed=((seed>>9)%100)/100*2-1;
    if(t){
      const rad=16+34*Math.sqrt(clamp(r.importance||1,1,5))/1.3+(r.pinned?10:0);
      r.p=[t.c[0]+Math.cos(a)*rad,t.c[1]+ySeed*rad*.65,t.c[2]+Math.sin(a)*rad];
    }else if(state.mode==='galaxy'){
      const f=clamp((r.ts-tmin)/Math.max(1,tmax-tmin),0,1);
      const ang=f*Math.PI*3.2+0.7;
      const rad=145+235*f;
      r.p=[Math.cos(ang)*rad,ySeed*42,Math.sin(ang)*rad];
    }else{
      const rad=420+(seed%140);
      r.p=[Math.cos(a)*rad,ySeed*60,Math.sin(a)*rad];
    }
  });
}

function distance3(a,b){
  const dx=a.p[0]-b.p[0],dy=a.p[1]-b.p[1],dz=a.p[2]-b.p[2];
  return Math.sqrt(dx*dx+dy*dy+dz*dz);
}

// 连线只在同一星座内部、且 3D 距离够近时建立；不同区域之间不硬连。
function buildLinks(){
  const groups=new Map();
  state.records.forEach(r=>{
    if(!r.primary) return;
    if(!groups.has(r.primary)) groups.set(r.primary,[]);
    groups.get(r.primary).push(r);
  });
  groups.forEach(list=>{
    list.sort((a,b)=>a.ts-b.ts);
    for(let i=1;i<list.length;i++){
      if(distance3(list[i],list[i-1])<=120) linkNear(list[i],list[i-1]);
    }
  });

  // 没有归类的星：只和附近最近的两颗连，避免一条线横跨整个星图。
  const free=state.records.filter(r=>!r.primary);
  free.forEach(a=>{
    const near=free
      .filter(b=>b!==a&&!a.near.includes(b))
      .map(b=>({b,d:distance3(a,b)}))
      .sort((x,y)=>x.d-y.d)
      .slice(0,2);
    near.forEach(x=>{ if(x.d<=95) linkNear(a,x.b); });
  });
}

function buildStats(){
  const times=state.records.map(r=>r.ts).sort((a,b)=>a-b);
  const from=times.length?new Date(times[0]):null;
  const to=times.length?new Date(times[times.length-1]):null;
  const span=from?`${from.getFullYear()}-${pad(from.getMonth()+1)}-${pad(from.getDate())} → ${to.getFullYear()}-${pad(to.getMonth()+1)}-${pad(to.getDate())}`:'—';
  $('#stats').innerHTML=`<span class="pill"><i></i>${esc(DATA.character)}</span>`
    +`<span class="pill">星体 <b>${state.records.length}</b></span>`
    +`<span class="pill">星座 <b>${state.topics.length}</b></span>`
    +`<span class="pill">人物 <b>${state.people.length}</b></span>`
    +`<span class="pill">${span}</span>`
    +`<span class="pill">星图 <b>v1.2</b></span>`;
}
function buildLegend(){
  $('#legend').innerHTML=[1,2,3,4,5].map(l=>
    `<span><i style="background:${LAYER_COLORS[l]};box-shadow:0 0 8px ${LAYER_COLORS[l]}"></i>L${l} ${LAYER_NAMES[l]}</span>`
  ).join('')+`<span><i style="background:#7dd3fc"></i>同星座连线</span><span><i style="background:#94a3b8"></i>星座 = 人物/标签/中文实体</span>`;
}

function recordMatches(r){
  if(!state.search) return true;
  const q=state.search.toLowerCase();
  if((r.title||'').toLowerCase().includes(q)) return true;
  if((r.summary||'').toLowerCase().includes(q)) return true;
  if((r.id||'').toLowerCase().includes(q)) return true;
  if((r.tags||[]).some(t=>String(t).toLowerCase().includes(q))) return true;
  if((r.entities||[]).some(t=>String(t).toLowerCase().includes(q))) return true;
  return false;
}
function recordVisible(r){
  if(!state.layers.has(r.level)) return false;
  if(state.onlyPinned&&!r.pinned&&r.level<5) return false;
  if(r.archived&&!state.includeArchived) return false;
  return recordMatches(r);
}
function topicVisible(t){
  return t.records.some(recordVisible);
}

function renderList(){
  const list=$('#list');
  if(state.tab==='topics'){
    const rows=state.topics.filter(topicVisible).slice(0,220).map(t=>
      `<div class="row" data-topic="${esc(t.name)}">
        <span class="dot" style="background:${t.color};color:${t.color}"></span>
        <div class="row-main">
          <div class="row-title">${esc(t.name)}</div>
          <div class="row-meta"><em>${TYPE_NAMES[t.type]||'概念'}</em><span>${t.count} 条记忆</span></div>
        </div>
      </div>`).join('');
    list.innerHTML=rows||`<div class="empty">没有命中的星座。放宽层级或清空搜索。</div>`;
    return;
  }
  const rows=state.records.filter(recordVisible)
    .sort((a,b)=>b.ts-a.ts)
    .map(r=>`<div class="row${state.selected&&state.selected.id===r.id?' on':''}" data-id="${esc(r.id)}">
      <span class="dot" style="background:${LAYER_COLORS[r.level]||'#94a3b8'};color:${LAYER_COLORS[r.level]||'#94a3b8'}"></span>
      <div class="row-main">
        <div class="row-title">${esc(r.title)}</div>
        <div class="row-meta"><em>L${r.level} ${LAYER_NAMES[r.level]||''}</em><span>${esc(r.time.slice(0,10))}</span>${r.pinned?'<span>常驻</span>':''}${r.archived?'<span>归档</span>':''}</div>
      </div>
    </div>`).join('');
  list.innerHTML=rows||`<div class="empty">没有命中的星体。放宽层级或清空搜索。</div>`;
}
$('#list').addEventListener('click',e=>{
  const topic=e.target.closest('[data-topic]');
  if(topic){ focusTopic(topic.dataset.topic); return; }
  const row=e.target.closest('[data-id]');
  if(row){ const r=state.records.find(x=>x.id===row.dataset.id); if(r) selectRecord(r,false); }
});
$('#tabRecords').onclick=()=>{state.tab='records';$('#tabRecords').classList.add('on');$('#tabTopics').classList.remove('on');renderList();};
$('#tabTopics').onclick=()=>{state.tab='topics';$('#tabTopics').classList.add('on');$('#tabRecords').classList.remove('on');renderList();};

function setLeft(open){ document.body.classList.toggle('left-collapsed',!open); }
$('#leftCollapse').onclick=()=>setLeft(false);
$('#leftShow').onclick=()=>setLeft(true);
setLeft(window.innerWidth>1180);

function focusTopic(name){
  state.focusTopic=state.focusTopic===name?'':name;
  state.selected=null; $('#right').classList.remove('open');
  if(state.focusTopic) showTopic(state.topicMap.get(state.focusTopic));
  state.flashUntil=performance.now()+2200;
  renderList();
}
function selectRecord(r,deep){
  state.selected=r; state.focusTopic='';
  showRecord(r);
  state.flashUntil=performance.now()+2200;
  renderList();
  if(deep) $('#search').value=state.search;
}

function showRecord(r){
  $('#detailTitle').textContent='星体详情';
  $('#detailId').textContent=r.id;
  const facts=state.facts.filter(f=>f.sourceRecordId===r.id
    || (r.entities||[]).some(e=>f.subject===e||String(f.value||'').includes(e))).slice(0,6);
  const related=state.records.filter(x=>x.id!==r.id&&x.primary&&x.primary===r.primary)
    .sort((a,b)=>b.ts-a.ts).slice(0,5);
  const tags=(r.tags||[]).filter(Boolean);
  const ents=(r.entities||[]).filter(Boolean);
  const body=`
    <div class="d-title">${esc(r.title)}</div>
    <div class="badges">
      <span class="badge l${r.level}">L${r.level} ${LAYER_NAMES[r.level]||''}</span>
      <span class="badge">${esc(KIND_NAMES[r.kind]||r.kind||'记录')}</span>
      <span class="badge">重要度 ${r.importance}/5</span>
      ${r.pinned?'<span class="badge warn">常驻</span>':''}
      ${r.archived?'<span class="badge">已归档</span>':''}
      ${r.refuted?'<span class="badge bad">已纠错</span>':''}
      ${r.scope&&r.scope!=='main'?'<span class="badge">'+esc(r.scope)+'</span>':''}
    </div>
    <div class="kv"><span>时间 <b>${esc(r.time)}</b></span><span>采用 <b>${r.access||0}</b></span><span>提及 <b>${r.mention||0}</b></span></div>
    ${tags.length?`<div class="block"><h4>标签</h4><div class="tags">${tags.map(t=>`<span class="tag" data-tag="${esc(t)}">${esc(t)}</span>`).join('')}</div></div>`:''}
    ${ents.length?`<div class="block"><h4>实体</h4><div class="tags">${ents.map(t=>`<span class="tag" data-tag="${esc(t)}">${esc(t)}</span>`).join('')}</div></div>`:''}
    ${r.summary?`<div class="block"><h4>摘要</h4><p>${esc(r.summary)}</p></div>`:''}
    ${r.excerpt?`<div class="block"><h4>正文摘录</h4><p>${esc(r.excerpt)}</p></div>`:''}
    ${facts.length?`<div class="block"><h4>相关事实</h4><div class="mini">${facts.map(f=>`<div class="mini-item">${esc(f.subject)} · ${esc(f.attribute)}：${esc(f.value)}${f.status==='conflict'?'（有冲突）':''}</div>`).join('')}</div></div>`:''}
    ${related.length?`<div class="block"><h4>同一星座</h4><div class="mini">${related.map(x=>`<div class="mini-item" data-rel="${esc(x.id)}">${esc(x.title)} · ${esc(x.time.slice(0,10))}</div>`).join('')}</div></div>`:''}
    <div class="actions">
      <button class="action primary" id="copyId">复制记忆号</button>
      <button class="action" id="copyText">复制标题与摘要</button>
      <button class="action" id="onlyTopic">只看这个星座</button>
    </div>`;
  $('#detailBody').innerHTML=body;
  $('#right').classList.add('open');
  $('#detailBody').querySelectorAll('[data-tag]').forEach(el=>el.onclick=()=>{
    const t=state.topicMap.get(el.dataset.tag);
    if(t){state.focusTopic=t.name;showTopic(t);renderList();state.flashUntil=performance.now()+2200;}
  });
  $('#detailBody').querySelectorAll('[data-rel]').forEach(el=>el.onclick=()=>{
    const x=state.records.find(v=>v.id===el.dataset.rel); if(x) selectRecord(x,false);
  });
  const copyId=$('#copyId'); if(copyId) copyId.onclick=()=>copy(r.id);
  const copyText=$('#copyText'); if(copyText) copyText.onclick=()=>copy(r.title+'\n'+r.summary);
  const only=$('#onlyTopic'); if(only) only.onclick=()=>{ if(r.primary) focusTopic(r.primary); };
}
function showTopic(t){
  if(!t) return;
  $('#detailTitle').textContent='星座 · '+t.name;
  $('#detailId').textContent=(TYPE_NAMES[t.type]||'概念');
  const rs=t.records.slice().sort((a,b)=>b.ts-a.ts).slice(0,14);
  $('#detailBody').innerHTML=`
    <div class="d-title">${esc(t.name)}</div>
    <div class="badges"><span class="badge" style="color:${t.color}">${TYPE_NAMES[t.type]||'概念'}</span><span class="badge">${t.count} 条记忆</span></div>
    <div class="block"><h4>关联星体</h4><div class="mini">${rs.map(r=>`<div class="mini-item" data-rel="${esc(r.id)}">${esc(r.title)} · L${r.level} · ${esc(r.time.slice(0,10))}</div>`).join('')||'<div class="empty">没有可列出的星体。</div>'}</div></div>
    <div class="actions"><button class="action" id="clearFocus">取消星座聚焦</button></div>`;
  $('#right').classList.add('open');
  $('#detailBody').querySelectorAll('[data-rel]').forEach(el=>el.onclick=()=>{
    const x=state.records.find(v=>v.id===el.dataset.rel); if(x) selectRecord(x,false);
  });
  $('#clearFocus').onclick=()=>{ state.focusTopic=''; $('#right').classList.remove('open'); renderList(); };
}
function copy(text){
  const v=text||'';
  if(navigator.clipboard&&navigator.clipboard.writeText){navigator.clipboard.writeText(v).catch(()=>{});}
  else{const ta=document.createElement('textarea');ta.value=v;document.body.appendChild(ta);ta.select();try{document.execCommand('copy');}catch(e){}document.body.removeChild(ta);}
}
$('#closeDetail').onclick=()=>{ $('#right').classList.remove('open'); state.selected=null; state.focusTopic=''; renderList(); };

$('#layerChips').addEventListener('click',e=>{
  const b=e.target.closest('[data-layer]');
  if(b){ const l=+b.dataset.layer; if(state.layers.has(l))state.layers.delete(l); else state.layers.add(l); b.classList.toggle('on'); renderList(); return; }
  if(e.target.closest('#chipPinned')){ state.onlyPinned=!state.onlyPinned; e.target.closest('#chipPinned').classList.toggle('on',state.onlyPinned); renderList(); return; }
  if(e.target.closest('#chipArchived')){ state.includeArchived=!state.includeArchived; e.target.closest('#chipArchived').classList.toggle('on',state.includeArchived); renderList(); }
});
$('#search').addEventListener('input',e=>{ state.search=e.target.value.trim(); renderList(); });
$('#search').addEventListener('keydown',e=>{
  if(e.key==='Enter'){
    const hit=state.records.find(recordVisible);
    if(hit) selectRecord(hit,false);
  }
});
function setMode(m){
  state.mode=m;
  $('#modeGalaxy').classList.toggle('on',m==='galaxy');
  $('#modeCluster').classList.toggle('on',m==='cluster');
  layout();
  state.flashUntil=performance.now()+1600;
}
$('#modeGalaxy').onclick=()=>setMode('galaxy');
$('#modeCluster').onclick=()=>setMode('cluster');
$('#toggleLinks').onclick=()=>{ state.showLinks=!state.showLinks; $('#toggleLinks').classList.toggle('on',state.showLinks); };
$('#toggleLabels').onclick=()=>{ state.showLabels=!state.showLabels; $('#toggleLabels').classList.toggle('on',state.showLabels); };
$('#resetView').onclick=()=>{ cam.yaw=.55; cam.pitch=-.50; cam.zoom=.98; cam.auto=true; };

let bg=null, bgKey='';
function resize(){
  const dpr=Math.min(2,window.devicePixelRatio||1);
  canvas.width=innerWidth*dpr; canvas.height=innerHeight*dpr;
  canvas.style.width=innerWidth+'px'; canvas.style.height=innerHeight+'px';
  ctx.setTransform(dpr,0,0,dpr,0,0);
  bg=null;
}
window.addEventListener('resize',resize);

function makeBackground(){
  const key=innerWidth+'x'+innerHeight;
  if(bg&&bgKey===key) return bg;
  bgKey=key;
  const c=document.createElement('canvas');
  c.width=canvas.width; c.height=canvas.height;
  const g=c.getContext('2d');
  g.setTransform(canvas.width/innerWidth,0,0,canvas.height/innerHeight,0,0);
  const w=innerWidth,h=innerHeight;
  const base=g.createRadialGradient(w*.5,h*.42,40,w*.5,h*.42,Math.max(w,h)*.78);
  base.addColorStop(0,'#0b1426'); base.addColorStop(.45,'#070d1a'); base.addColorStop(1,'#03050c');
  g.fillStyle=base; g.fillRect(0,0,w,h);
  const neb=[[.22,.28,'rgba(99,102,241,.14)'],[.76,.22,'rgba(14,165,233,.12)'],[.62,.78,'rgba(217,70,239,.10)'],[.30,.72,'rgba(16,185,129,.08)']];
  neb.forEach(([x,y,color])=>{
    const r=Math.max(w,h)*(.28+Math.random()*.16);
    const rg=g.createRadialGradient(w*x,h*y,0,w*x,h*y,r);
    rg.addColorStop(0,color); rg.addColorStop(1,'rgba(0,0,0,0)');
    g.fillStyle=rg; g.fillRect(0,0,w,h);
  });
  let seed=20261124;
  const rnd=()=>{seed=(seed*1664525+1013904223)>>>0;return seed/4294967296;};
  for(let i=0;i<560;i++){
    const x=rnd()*w,y=rnd()*h,r=rnd()*1.1+.2,a=.18+rnd()*.6;
    g.fillStyle='rgba(226,232,240,'+a.toFixed(2)+')';
    g.beginPath(); g.arc(x,y,r,0,7); g.fill();
  }
  bg=c; return c;
}

function rot(p){
  const cy=Math.cos(cam.yaw), sy=Math.sin(cam.yaw);
  const x=p[0]*cy-p[2]*sy;
  let z=p[0]*sy+p[2]*cy;
  const cp=Math.cos(cam.pitch), sp=Math.sin(cam.pitch);
  const y=p[1]*cp-z*sp;
  z=p[1]*sp+z*cp;
  return [x,y,z];
}
function project(p){
  const [x,y,z0]=rot(p);
  const z=clamp(z0,-620,900);
  const f=1400/Math.max(760,1400+z+cam.dist);
  return {x:innerWidth/2+x*f*cam.zoom,y:innerHeight/2+y*f*cam.zoom,s:f*cam.zoom,z:z0};
}

function focusActive(){ return !!state.focusTopic||!!state.search||state.onlyPinned||!state.includeArchived||state.layers.size<5; }
function inFocus(r){
  if(state.focusTopic){ const t=state.topicMap.get(state.focusTopic); return t&&t.records.includes(r); }
  return true;
}

const sprites=new Map();
function sprite(color){
  if(sprites.has(color)) return sprites.get(color);
  const s=64,c=document.createElement('canvas');c.width=c.height=s;
  const g=c.getContext('2d');
  const rg=g.createRadialGradient(s/2,s/2,0,s/2,s/2,s/2);
  rg.addColorStop(0,'#fff'); rg.addColorStop(.18,color); rg.addColorStop(.42,color+'99'); rg.addColorStop(1,color+'00');
  g.fillStyle=rg; g.fillRect(0,0,s,s);
  sprites.set(color,c); return c;
}
function colorAlpha(hex,a){
  if(!hex||hex[0]!=='#') return 'rgba(148,163,184,'+a+')';
  const h=hex.length===7?hex.slice(1):'94a3b8';
  const r=parseInt(h.slice(0,2),16),g=parseInt(h.slice(2,4),16),b=parseInt(h.slice(4,6),16);
  return 'rgba('+r+','+g+','+b+','+a+')';
}

let last=0;
function frame(now){
  if(!last) last=now;
  const dt=Math.min(50,now-last); last=now;
  if(cam.auto&&!cam.dragging) cam.yaw+=dt*0.000045;
  draw(now);
  requestAnimationFrame(frame);
}

function draw(now){
  const w=innerWidth,h=innerHeight;
  const background=makeBackground();
  ctx.drawImage(background,0,0,w,h);

  const labelBoxes=[];
  function tryLabel(x,y,text,font,color,align){
    ctx.font=font;
    const tw=ctx.measureText(text).width;
    const bx=align==='center'?x-tw/2:x;
    const by=y-11;
    for(const b of labelBoxes){
      if(bx<b.x+b.w+5&&bx+tw+5>b.x&&by<b.y+13&&by+13>b.y) return false;
    }
    labelBoxes.push({x:bx,y:by,w:tw,h:13});
    ctx.fillStyle=color; ctx.textAlign=align||'left';
    ctx.shadowColor='rgba(0,0,0,.72)'; ctx.shadowBlur=4;
    ctx.fillText(text,x,y);
    ctx.shadowBlur=0;
    return true;
  }

  const active=focusActive();
  const dimming=active||state.selected;
  const selectedId=state.selected?state.selected.id:'';
  const topic=state.focusTopic?state.topicMap.get(state.focusTopic):null;

  // 每个星座一团很淡的区域光晕，先把区域分开再看连线
  state.topics.forEach(t=>{
    if(!topicVisible(t)&&!topic) return;
    const p=project(t.c);
    const rad=clamp(58+Math.log2(t.count+1)*16,50,130)*Math.max(.65,p.s);
    const g=ctx.createRadialGradient(p.x,p.y,0,p.x,p.y,rad);
    g.addColorStop(0,colorAlpha(t.color,.12));
    g.addColorStop(.55,colorAlpha(t.color,.045));
    g.addColorStop(1,colorAlpha(t.color,0));
    ctx.fillStyle=g;
    ctx.beginPath();ctx.arc(p.x,p.y,rad,0,7);ctx.fill();
  });

  // 连线：同星座星体之间是主线，星体到锚点是淡淡的归属线
  if(state.showLinks){
    const drawn=new Set();
    state.records.forEach(r=>{
      if(!r.p||!recordVisible(r)) return;
      const t=state.topicMap.get(r.primary);
      (r.near||[]).forEach(o=>{
        if(!o.p||!recordVisible(o)) return;
        const key=r.id<o.id?r.id+'|'+o.id:o.id+'|'+r.id;
        if(drawn.has(key)) return;
        drawn.add(key);
        const a=project(r.p), b=project(o.p);
        let alpha=.5;
        const touchesSel=state.selected&&(r.id===state.selected.id||o.id===state.selected.id);
        if(touchesSel) alpha=.95;
        if(topic&&topic.name===r.primary) alpha=Math.max(alpha,.72);
        ctx.save();
        ctx.shadowColor=colorAlpha(t?t.color:'#94a3b8',.55);
        ctx.shadowBlur=5;
        ctx.strokeStyle=colorAlpha(t?t.color:'#94a3b8',alpha);
        ctx.lineWidth=touchesSel?1.8:1.15;
        ctx.beginPath();ctx.moveTo(a.x,a.y);ctx.lineTo(b.x,b.y);ctx.stroke();
        ctx.restore();
      });
    });

    ctx.lineWidth=.6;
    state.records.forEach(r=>{
      if(!r.p) return;
      const t=state.topicMap.get(r.primary); if(!t) return;
      if(!recordVisible(r)) return;
      const a=project(r.p), b=project(t.c);
      let alpha=.075;
      if(topic&&topic.name===t.name) alpha=.26;
      if(state.selected&&state.selected.id===r.id) alpha=.42;
      ctx.strokeStyle=colorAlpha(t.color,alpha);
      ctx.beginPath();ctx.moveTo(a.x,a.y);ctx.lineTo(b.x,b.y);ctx.stroke();
    });
  }

  // 星座锚点
  state.topics.forEach(t=>{
    if(!topicVisible(t)&&!topic) return;
    const p=project(t.c);
    const size=clamp(2.6+Math.log2(t.count+1)*1.5,3.2,9)*Math.max(.72,p.s);
    const isFocus=topic&&topic.name===t.name;
    ctx.save();
    ctx.shadowBlur=isFocus?22:8; ctx.shadowColor=t.color;
    ctx.strokeStyle=colorAlpha(t.color,isFocus?.95:.46);
    ctx.lineWidth=isFocus?1.8:1;
    ctx.beginPath();ctx.arc(p.x,p.y,size,0,7);ctx.stroke();
    ctx.fillStyle=colorAlpha(t.color,isFocus?.26:.10);
    ctx.beginPath();ctx.arc(p.x,p.y,size,0,7);ctx.fill();
    ctx.restore();
    const showLabel=isFocus||(state.showLabels&&state.labelTopics.has(t.name));
    if(showLabel){
      tryLabel(p.x,p.y-size-6,t.name,
        (isFocus?'800 ':'700 ')+'10.5px -apple-system,"PingFang SC","Microsoft YaHei",sans-serif',
        colorAlpha('#dbe6f3',isFocus?1:.78),'center');
    }
  });

  // 星体：远 → 近
  const nodes=[];
  state.records.forEach(r=>{
    if(!r.p||!recordVisible(r)) return;
    const p=project(r.p);
    nodes.push({r,p});
  });
  nodes.sort((a,b)=>b.p.z-a.p.z);

  nodes.forEach(({r,p})=>{
    const color=LAYER_COLORS[r.level]||'#94a3b8';
    const base=2.0+(r.importance||1)*.85+Math.log2((r.access||0)+1)*.35;
    const rad=clamp(base*p.s,1.6,8);
    let alpha=r.archived?.28:1;
    if(!recordVisible(r)) alpha*=.16;
    if(dimming&&selectedId&&r.id!==selectedId){
      const sel=state.selected;
      let related=false;
      if(sel&&sel.primary&&r.primary===sel.primary) related=true;
      if(topic&&topic.records.includes(r)) related=true;
      if(!related) alpha*=.20;
    }
    if(topic&&!topic.records.includes(r)) alpha*=.12;
    const isSel=r.id===selectedId;
    const isHover=state.hovered&&state.hovered.type==='record'&&state.hovered.record.id===r.id;
    if(isSel||isHover){
      ctx.save();
      ctx.strokeStyle=colorAlpha(color,.95);ctx.lineWidth=1.4;
      ctx.beginPath();ctx.arc(p.x,p.y,rad+4,0,7);ctx.stroke();
      ctx.restore();
    }
    ctx.globalAlpha=alpha;
    const s=Math.max(10,rad*6);
    ctx.drawImage(sprite(color),p.x-s/2,p.y-s/2,s,s);
    ctx.fillStyle=colorAlpha('#ffffff',alpha*.9);
    ctx.beginPath();ctx.arc(p.x,p.y,Math.max(.8,rad*.32),0,7);ctx.fill();
    if(r.pinned){
      ctx.strokeStyle=colorAlpha('#fbbf24',alpha*.8);ctx.lineWidth=.8;
      ctx.beginPath();ctx.arc(p.x,p.y,rad+2.2,0,7);ctx.stroke();
    }
    if(r.refuted){
      ctx.strokeStyle=colorAlpha('#f87171',alpha*.9);ctx.lineWidth=1.2;
      ctx.beginPath();ctx.moveTo(p.x-rad,p.y-rad);ctx.lineTo(p.x+rad,p.y+rad);
      ctx.moveTo(p.x+rad,p.y-rad);ctx.lineTo(p.x-rad,p.y+rad);ctx.stroke();
    }
    ctx.globalAlpha=1;

    const labelWorthy=isSel||isHover||(state.showLabels&&state.heroIds.has(r.id));
    if(labelWorthy&&alpha>.25&&p.z<460){
      const text=r.title.length>14?r.title.slice(0,14)+'…':r.title;
      tryLabel(p.x+rad+5,p.y+3.5,text,
        '600 10.5px -apple-system,"PingFang SC","Microsoft YaHei",sans-serif',
        colorAlpha('#c9d6e6',alpha*.9),'left');
    }
    if(isSel&&now<state.flashUntil+600){
      const t=(now%1200)/1200;
      ctx.strokeStyle=colorAlpha(color,.6*(1-t));ctx.lineWidth=1.2;
      ctx.beginPath();ctx.arc(p.x,p.y,rad+6+t*22,0,7);ctx.stroke();
    }
  });
}

// 交互
canvas.addEventListener('pointerdown',e=>{
  cam.dragging=true; cam.lastX=e.clientX; cam.lastY=e.clientY; cam.moved=0;
  canvas.classList.add('dragging'); canvas.setPointerCapture(e.pointerId);
});
canvas.addEventListener('pointermove',e=>{
  if(cam.dragging){
    const dx=e.clientX-cam.lastX, dy=e.clientY-cam.lastY;
    cam.lastX=e.clientX; cam.lastY=e.clientY;
    cam.moved+=Math.abs(dx)+Math.abs(dy);
    cam.yaw+=dx*.0055; cam.pitch=clamp(cam.pitch+dy*.0042,-1.35,1.35);
    return;
  }
  const hit=pick(e.clientX,e.clientY);
  const tip=$('#tip');
  if(hit){
    state.hovered=hit;
    tip.innerHTML=hit.type==='topic'
      ?`<b>${esc(hit.topic.name)}</b><span>${TYPE_NAMES[hit.topic.type]||'概念'} · ${hit.topic.count} 条记忆</span>`
      :`<b>${esc(hit.record.title)}</b><span>L${hit.record.level} ${LAYER_NAMES[hit.record.level]||''} · ${esc(hit.record.time.slice(0,10))}</span>`;
    tip.style.left=Math.min(e.clientX+14,innerWidth-330)+'px';
    tip.style.top=Math.min(e.clientY+16,innerHeight-90)+'px';
    tip.classList.add('on');
    canvas.style.cursor='pointer';
  }else{
    state.hovered=null; tip.classList.remove('on'); canvas.style.cursor=cam.dragging?'grabbing':'grab';
  }
});
canvas.addEventListener('pointerup',e=>{
  const moved=cam.moved; cam.dragging=false; canvas.classList.remove('dragging');
  if(moved<6){
    const hit=pick(e.clientX,e.clientY);
    if(hit){
      if(hit.type==='record') selectRecord(hit.record,false);
      else focusTopic(hit.topic.name);
    }
  }
});
canvas.addEventListener('pointerleave',()=>{cam.dragging=false;canvas.classList.remove('dragging');$('#tip').classList.remove('on');});
canvas.addEventListener('wheel',e=>{
  e.preventDefault();
  cam.zoom=clamp(cam.zoom*(e.deltaY>0?.9:1.1),.32,4.2);
},{passive:false});
window.addEventListener('keydown',e=>{
  if(e.key==='Escape'){ $('#right').classList.remove('open'); state.selected=null; state.focusTopic=''; renderList(); }
  if(e.code==='Space'&&document.activeElement!==$('#search')){ e.preventDefault(); cam.auto=!cam.auto; }
});

function pick(x,y){
  let best=null,bestD=1e9;
  state.records.forEach(r=>{
    if(!r.p) return;
    if(!recordVisible(r)&&!(r.archived&&!state.includeArchived)) return;
    const p=project(r.p);
    const rad=6+clamp((r.importance||1)*1.2,1,7);
    const d=(p.x-x)**2+(p.y-y)**2;
    if(d<rad*rad&&p.z<bestD){bestD=p.z;best={type:'record',record:r};}
  });
  state.topics.forEach(t=>{
    if(!topicVisible(t)) return;
    const p=project(t.c);
    const rad=10+clamp(Math.log2(t.count+1)*2,2,9);
    const d=(p.x-x)**2+(p.y-y)**2;
    if(d<rad*rad&&p.z<bestD){bestD=p.z;best={type:'topic',topic:t};}
  });
  return best;
}

// 深链：#focus=记忆号
function applyDeepLink(){
  let id=FOCUS_ID||'';
  if(!id){
    const m=(location.hash||'').match(/focus=([^&]+)/);
    if(!m) return;
    id=decodeURIComponent(m[1]);
  }
  const r=state.records.find(x=>x.id.toLowerCase()===id.toLowerCase());
  if(r){ setTimeout(()=>selectRecord(r,true),120); }
}

prepare();
resize();
applyDeepLink();
requestAnimationFrame(frame);
</script>
</body>
</html>
""";
}
