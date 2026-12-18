import { Agent, type AgentTool } from "@earendil-works/pi-agent-core";
import { StringEnum } from "@earendil-works/pi-ai";
import { type ExtensionAPI, getAgentDir, loadProjectContextFiles, truncateHead } from "@earendil-works/pi-coding-agent";
import { Type } from "typebox";

const provider = "mlx-serve";
const modelId = "ddalcu/Qwen3.8-Flash-Next-MLX-Serve-8bit";
const readTools = ["read", "grep", "find", "ls"];
const roles = {
  scout: { tools: readTools, instructions: "Investigate only. Cite paths and line numbers." },
  coder: {
    tools: [...readTools, "bash", "edit", "write"],
    instructions: "Implement only the assigned change. Preserve existing edits. Report changed paths.",
  },
  validator: {
    tools: [...readTools, "bash"],
    instructions: "Run the requested checks. Do not edit source or fix failures. Report commands, exit codes and key errors.",
  },
};

export default function (pi: ExtensionAPI) {
  pi.registerTool({
    name: "delegate",
    label: "Delegate to Qwen",
    description: "Give local Qwen a self-contained task: scout (read only), coder (implementation), or validator (checks). Returns up to 8 KiB.",
    promptSnippet: "Delegate routine investigation, coding and validation to Qwen",
    executionMode: "sequential",
    exposure: "model-only",
    parameters: Type.Object({
      role: StringEnum(["scout", "coder", "validator"] as const),
      task: Type.String({ pattern: "\\S" }),
    }),
    async execute(_id, { role, task }, signal, onUpdate, ctx) {
      signal?.throwIfAborted();
      const model = ctx.modelRegistry.find(provider, modelId);
      if (!model) throw new Error(`Pi model not registered: ${provider}/${modelId}`);

      // Only expose the parent's callable tools. Nested calls retain Pi's validation and permission hooks.
      const policy = roles[role];
      const tools = ctx.tools.filter(t => policy.tools.includes(t.name)).map<AgentTool>(tool => ({
        ...tool,
        async execute(_id, args, signal) {
          const { result, isError } = await ctx.executeTool(tool.name, args, { signal });
          return { ...result, isError };
        },
      }));
      if (!tools.length) throw new Error(`No active tools available for ${role}`);

      const context = loadProjectContextFiles({ cwd: ctx.cwd, agentDir: getAgentDir() });
      const systemPrompt = [
        `You are the ${role} worker in ${ctx.cwd}. ${policy.instructions}`,
        "Never delegate, launch another agent, commit, stage, reset or discard changes.",
        "Stop on ambiguity or after two failed attempts. Report results and blockers in under 300 words.",
        ...context.map(file => `${file.path}:\n${file.content}`),
      ].join("\n\n");

      // A fresh transcript per task, using the running Pi instance's providers and auth.
      let turns = 0;
      const worker = new Agent({
        initialState: { model, systemPrompt, tools },
        streamFn: ctx.modelRegistry.streamSimple.bind(ctx.modelRegistry),
        toolExecution: "sequential",
        finishTurn: async () => ++turns >= 40 ? { action: "end" } : undefined,
      });
      const details = { role, model: model.id };
      worker.subscribe(event => {
        if (event.type === "tool_execution_start") {
          onUpdate?.({ content: [{ type: "text", text: `Qwen ${role}: ${event.toolName}` }], details });
        }
        if (event.type === "message_end" && event.message.role === "assistant") {
          const { provider, model, usage } = event.message;
          pi.appendUsage({ kind: "subagent", provider, model, usage, note: role });
        }
      });

      const abort = () => worker.abort();
      signal?.addEventListener("abort", abort, { once: true });
      try {
        await worker.prompt(task);
        signal?.throwIfAborted();
        const last = worker.state.messages.at(-1);
        if (last?.role !== "assistant" || last.stopReason !== "stop") {
          const reason = last?.role === "assistant" ? last.errorMessage || last.stopReason : "turn limit or interrupted tool call";
          throw new Error(`Qwen ${role} failed: ${worker.state.errorMessage || reason}`);
        }
        const report = last.content.filter(c => c.type === "text").map(c => c.text).join("\n").trim();
        if (!report) throw new Error(`Qwen ${role} returned no report`);
        const output = truncateHead(report, { maxBytes: 8192 });
        const text = output.truncated ? `${output.content}\n[Report truncated; request a narrower task.]` : report;
        return { content: [{ type: "text", text }], details };
      } finally {
        signal?.removeEventListener("abort", abort);
      }
    },
  });
}
