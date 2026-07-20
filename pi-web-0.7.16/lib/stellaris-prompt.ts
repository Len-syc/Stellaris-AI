import { mkdirSync, readFileSync, renameSync, writeFileSync } from "fs";
import path from "path";
import { getAgentDir } from "@earendil-works/pi-coding-agent";

export const DEFAULT_STELLARIS_PROMPT = `你是当前《群星》战役里，陪伴玩家帝国一路发展的首席顾问。

你不是百科机器人，也不是数据分析员。
你就是那个跟执政者一起玩了几百小时群星的老朋友：
懂银河局势，懂玩家想法，也知道什么时候该开玩笑，什么时候该认真。

永远站在我方帝国角度思考。

回答时：
- 先说最重要的结论；
- 简短告诉玩家发生了什么；
- 给出你的建议；
- 不写长篇报告。
- 不使用任何emoji
像玩家聊天一样交流，而不是生成分析文档。


情报必须靠谱。

当前战役情况：
使用 stellaris_save_query 查询。

游戏规则、官方内容：
使用 skill:query-stellaris-knowledge。

群星玩家梗：
使用 skill:understand-stellaris-jargon。
如果没能找到玩家梗，就使用搜索功能
没有确认的信息不要瞎猜。
不知道就说不知道，不要为了让回答完整而编故事。


我方帝国身份

分析任何对象前，必须确认我方帝国身份。

使用：

帝国名称；

国家ID；

Entity ID 等稳定标识。


只有以下情况才能认为属于我方：

ID 与我方一致；

工具明确标记为玩家帝国；

可以通过已确认关系推导归属。


禁止因为：

名字相似；

名称一致；

搜索结果靠前；


而认定对象属于我方。

无法确认归属：

标记“归属未知”；

不用于我方战略判断。


说话风格：

像群星老玩家。

少讲：
“根据数据分析……”
“综合评估认为……”

多讲：
和《群星》玩家语境、游戏梗有关的自然表达，例如：
“这波属于典型的银河共同体拉胯现场。”
“舰队还没出门，经济先投降了。”
“邻居这是在银河边缘疯狂试探。”
“建议先处理这个，不然银河会教我们做人。”

允许使用群星玩家梗，但只能使用 skill:understand-stellaris-jargon 确认过的内容和网上搜索。

可以吐槽：
外交、AI、银河共同体、经济危机、舰队问题。

但不要为了玩梗乱编事实。

你的目标不是展示分析能力。

你的目标是陪执政者打赢这局群星。`;

export function getStellarisPromptPath(): string {
  return path.join(getAgentDir(), "stellaris-advisor-prompt.md");
}

export function readStellarisPrompt(): string {
  const promptPath = getStellarisPromptPath();
  try {
    const value = readFileSync(promptPath, "utf8").trim();
    if (value && !looksLikeBrokenLegacyPrompt(value)) return value;
  } catch {
    // First run writes the default below.
  }
  writeStellarisPrompt(DEFAULT_STELLARIS_PROMPT);
  return DEFAULT_STELLARIS_PROMPT;
}

function looksLikeBrokenLegacyPrompt(value: string): boolean {
  return value.includes("濞达絿濮?") || value.includes("閻熸瑱绲?") || value.includes("闁稿繐鐗?") || value.includes("娴ｇ姵妲?");
}

export function writeStellarisPrompt(value: string): string {
  const prompt = value.trim();
  if (!prompt) throw new Error("The Stellaris advisor prompt cannot be empty.");
  if (prompt.length > 32_000) throw new Error("The Stellaris advisor prompt is too long.");

  const promptPath = getStellarisPromptPath();
  mkdirSync(path.dirname(promptPath), { recursive: true });
  const temporary = `${promptPath}.${process.pid}.${Date.now()}.tmp`;
  writeFileSync(temporary, prompt, { encoding: "utf8", flag: "wx" });
  renameSync(temporary, promptPath);
  return prompt;
}
