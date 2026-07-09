"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { Check, Copy, FileText, Loader2, RotateCcw, Send } from "lucide-react";
import {
  getProjectChatHistory,
  listProjectRagSources,
  sendProjectChatMessage,
  type ProjectChatMessage,
  type ProjectRagSource,
} from "@/lib/backend-client";
import type { ProjectDocument } from "@/lib/projects";

interface Props {
  projectId: string;
  docs: ProjectDocument[];
}

const sampleQuestions = [
  "Summarize the documents in this project.",
  "What key names, dates, and amounts are mentioned?",
  "Which document has the most important issues?",
  "What information is missing or unclear?",
];

type ChatSection = {
  key: string;
  title?: string;
  direction: "ltr" | "rtl";
  lines: string[];
};

const sourcePattern = /^(.*?)(\[(?:Source|المصدر):\s*.+\])$/;

function splitAssistantSections(content: string): ChatSection[] {
  const lines = content.replace(/\r\n/g, "\n").split("\n");
  const sections: ChatSection[] = [];
  let current: ChatSection | null = null;
  let intro: ChatSection | null = null;

  for (const line of lines) {
    const trimmed = line.trim();
    if (/^English:\s*$/i.test(trimmed)) {
      current = { key: "english", title: "English", direction: "ltr", lines: [] };
      sections.push(current);
      continue;
    }

    if (/^العربية:\s*$/.test(trimmed)) {
      current = { key: "arabic", title: "العربية", direction: "rtl", lines: [] };
      sections.push(current);
      continue;
    }

    if (!current) {
      intro ??= { key: "intro", direction: "ltr", lines: [] };
      intro.lines.push(line);
      continue;
    }

    current.lines.push(line);
  }

  const visibleSections = sections.filter((section) => section.lines.some((line) => line.trim()));
  if (intro?.lines.some((line) => line.trim())) {
    return [intro, ...visibleSections];
  }

  return visibleSections.length > 0 ? visibleSections : [{ key: "plain", direction: "ltr", lines }];
}

function splitSourceCitation(text: string) {
  const match = text.match(sourcePattern);
  if (!match) {
    return { text, source: null };
  }

  return {
    text: match[1].trimEnd(),
    source: match[2].slice(1, -1),
  };
}

function isSubheading(line: string) {
  const trimmed = line.trim();
  return (
    trimmed.length > 0 &&
    trimmed.length < 80 &&
    !/^[-*]\s+/.test(trimmed) &&
    !/[.:،]$/.test(trimmed)
  );
}

function AssistantContent({ content }: { content: string }) {
  const sections = splitAssistantSections(content);

  return (
    <div className="min-w-0 flex-1 space-y-3">
      {sections.map((section) => (
        <div
          key={section.key}
          dir={section.direction}
          className={`rounded-md border border-black/10 bg-background/70 px-3 py-3 ${
            section.direction === "rtl" ? "text-right" : "text-left"
          }`}
        >
          {section.title && (
            <div className="mb-2 inline-flex rounded-md bg-[var(--color-mist)] px-2 py-1 text-[11px] font-semibold uppercase tracking-normal text-muted-foreground">
              {section.title}
            </div>
          )}
          <div className="space-y-2 text-sm leading-relaxed">
            {section.lines.map((line, index) => {
              const trimmed = line.trim();
              if (!trimmed) {
                return null;
              }

              if (/^[-*]\s+/.test(trimmed)) {
                const { text, source } = splitSourceCitation(trimmed.replace(/^[-*]\s+/, ""));
                return (
                  <div key={`${section.key}-${index}`} className="flex gap-2">
                    <span className="mt-2 h-1.5 w-1.5 shrink-0 rounded-full bg-foreground/45" />
                    <div className="min-w-0">
                      <p>{text}</p>
                      {source && <p className="mt-1 text-[11px] leading-snug text-muted-foreground">{source}</p>}
                    </div>
                  </div>
                );
              }

              if (isSubheading(trimmed)) {
                return (
                  <h3 key={`${section.key}-${index}`} className="pt-1 text-xs font-semibold uppercase tracking-normal text-muted-foreground">
                    {trimmed}
                  </h3>
                );
              }

              const { text, source } = splitSourceCitation(trimmed);
              return (
                <div key={`${section.key}-${index}`}>
                  <p>{text}</p>
                  {source && <p className="mt-1 text-[11px] leading-snug text-muted-foreground">{source}</p>}
                </div>
              );
            })}
          </div>
        </div>
      ))}
    </div>
  );
}

export function ProjectRagChat({ projectId, docs }: Props) {
  const [sources, setSources] = useState<ProjectRagSource[]>([]);
  const [messages, setMessages] = useState<ProjectChatMessage[]>([]);
  const [sessionId, setSessionId] = useState<string | null>(null);
  const [question, setQuestion] = useState("");
  const [activeDocId, setActiveDocId] = useState<string | null>(null);
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [answering, setAnswering] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const messagesEndRef = useRef<HTMLDivElement | null>(null);

  const refresh = useCallback(async () => {
    setLoading(true);
    try {
      const [nextSources, nextMessages] = await Promise.all([
        listProjectRagSources(projectId),
        getProjectChatHistory(projectId, sessionId),
      ]);
      setSources(nextSources);
      setMessages(nextMessages);
      setError(null);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to load project chat");
    } finally {
      setLoading(false);
    }
  }, [projectId, sessionId]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  useEffect(() => {
    messagesEndRef.current?.scrollIntoView({ behavior: "smooth", block: "end" });
  }, [messages, answering]);

  const sourceById = new Map(sources.map((source) => [source.fileId, source]));

  const ask = async (overrideQuestion?: string) => {
    const text = (overrideQuestion ?? question).trim();
    if (!text || answering) return;
    setQuestion("");
    setAnswering(true);
    setError(null);

    const optimisticUser: ProjectChatMessage = {
      id: `local-${Date.now()}`,
      sessionId: sessionId ?? "",
      role: "user",
      content: text,
      sources: [],
      createdAt: new Date().toISOString(),
    };
    setMessages((current) => [...current, optimisticUser]);

    try {
      const response = await sendProjectChatMessage(projectId, text, sessionId);
      setSessionId(response.sessionId);
      const assistant: ProjectChatMessage = {
        id: `assistant-${Date.now()}`,
        sessionId: response.sessionId,
        role: "assistant",
        content: response.answer,
        sources: response.sources,
        confidenceScore: response.confidenceScore,
        createdAt: response.createdAt,
      };
      setMessages((current) => [...current, assistant]);
      void listProjectRagSources(projectId).then(setSources).catch(() => {});
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to send message");
    } finally {
      setAnswering(false);
    }
  };

  const startNewChat = () => {
    setMessages([]);
    setSessionId(null);
    setQuestion("");
    setActiveDocId(null);
    setError(null);
  };

  const copyAnswer = async (message: ProjectChatMessage) => {
    await navigator.clipboard.writeText(message.content);
    setCopiedId(message.id);
    window.setTimeout(() => setCopiedId(null), 1400);
  };

  return (
    <div className="grid gap-4 lg:grid-cols-[320px_1fr]">
      <section className="rounded-lg border hairline bg-surface">
        <div className="border-b hairline px-4 py-3">
          <h2 className="text-sm font-semibold">OCR documents</h2>
        </div>

        <div className="max-h-[520px] overflow-auto p-2">
          {docs.length === 0 ? (
            <p className="px-2 py-8 text-center text-xs text-muted-foreground">
              Run OCR extraction on documents in this project to make them available to chat.
            </p>
          ) : (
            docs.map((doc) => {
              const source = sourceById.get(doc.id);
              const status = source?.status ?? (doc.rawText ? "not indexed" : "no OCR text");
              return (
                <button
                  key={doc.id}
                  type="button"
                  onClick={() => {
                    setActiveDocId(doc.id);
                    setQuestion(`What are the key names, dates, and amounts in ${doc.fileName}?`);
                  }}
                  className={`w-full rounded-md px-2 py-2 text-left text-xs transition-colors hover:bg-[var(--color-mist)]/60 ${
                    activeDocId === doc.id ? "bg-[var(--color-mist)]" : ""
                  }`}
                >
                  <div className="flex items-start gap-2">
                    <FileText className="mt-0.5 h-3.5 w-3.5 text-muted-foreground" />
                    <div className="min-w-0 flex-1">
                      <div className="truncate font-medium" title={doc.fileName}>
                        {doc.fileName}
                      </div>
                      <div className="mt-1 flex items-center gap-2 text-[11px] text-muted-foreground">
                        <span>{source?.chunkCount ?? 0} chunks</span>
                        <span className={status === "failed" || status === "no OCR text" ? "text-red-700" : ""}>
                          {status}
                        </span>
                      </div>
                      {source?.error && <p className="mt-1 text-[11px] text-red-700">{source.error}</p>}
                    </div>
                  </div>
                </button>
              );
            })
          )}
        </div>
      </section>

      <section className="flex h-[620px] min-h-0 flex-col rounded-lg border hairline bg-surface">
        <div className="flex items-center justify-between gap-3 border-b hairline px-4 py-3">
          <h2 className="text-sm font-semibold">Project chat</h2>
          <button
            type="button"
            onClick={startNewChat}
            disabled={answering || messages.length === 0}
            className="inline-flex h-8 w-8 items-center justify-center rounded-md border hairline text-muted-foreground hover:bg-[var(--color-mist)] hover:text-foreground disabled:opacity-40"
            title="Start new chat"
            aria-label="Start new chat"
          >
            <RotateCcw className="h-3.5 w-3.5" />
          </button>
        </div>

        {error && (
          <div className="mx-4 mt-3 rounded-md border border-red-200 bg-red-50 px-3 py-2 text-xs text-red-700">
            {error}
          </div>
        )}

        <div className="min-h-0 flex-1 space-y-3 overflow-y-auto overscroll-contain p-4">
          {loading && messages.length === 0 ? (
            <p className="text-sm text-muted-foreground">Loading...</p>
          ) : messages.length === 0 ? (
            <div className="space-y-3">
              <p className="text-sm text-muted-foreground">
                Ask a question about the OCR text extracted from this project's documents.
              </p>
              <div className="flex flex-wrap gap-2">
                {sampleQuestions.map((sample) => (
                  <button
                    key={sample}
                    type="button"
                    onClick={() => void ask(sample)}
                    disabled={answering || docs.length === 0}
                    className="rounded-md border hairline px-3 py-1.5 text-xs text-muted-foreground transition-colors hover:bg-[var(--color-mist)] hover:text-foreground disabled:opacity-50"
                  >
                    {sample}
                  </button>
                ))}
              </div>
            </div>
          ) : (
            messages.map((message) => (
              <div
                key={message.id}
                className={`group rounded-lg px-3 py-2 text-sm ${
                  message.role === "user"
                    ? "ml-auto max-w-[86%] bg-primary text-primary-foreground"
                    : "max-w-[96%] bg-[var(--color-mist)] text-foreground"
                }`}
              >
                <div className="flex items-start gap-2">
                  {message.role === "assistant" ? (
                    <AssistantContent content={message.content} />
                  ) : (
                    <p className="min-w-0 flex-1 whitespace-pre-wrap">{message.content}</p>
                  )}
                  {message.role === "assistant" && (
                    <button
                      type="button"
                      onClick={() => void copyAnswer(message)}
                      className="mt-0.5 inline-flex h-7 w-7 shrink-0 items-center justify-center rounded-md text-muted-foreground opacity-0 transition-opacity hover:bg-background/70 hover:text-foreground group-hover:opacity-100 focus:opacity-100"
                      title="Copy answer"
                      aria-label="Copy answer"
                    >
                      {copiedId === message.id ? (
                        <Check className="h-3.5 w-3.5" />
                      ) : (
                        <Copy className="h-3.5 w-3.5" />
                      )}
                    </button>
                  )}
                </div>
                {message.role === "assistant" && message.sources.length > 0 && (
                  <div className="mt-2 flex flex-wrap gap-1.5 border-t border-black/10 pt-2 text-[11px] text-muted-foreground">
                    {message.sources.map((source) => (
                      <button
                        key={`${message.id}-${source.fileId}-${source.pageNumber ?? "p"}`}
                        type="button"
                        onClick={() => {
                          setActiveDocId(source.fileId);
                          setQuestion(`Tell me more from ${source.fileName}${source.pageNumber ? ` page ${source.pageNumber}` : ""}.`);
                        }}
                        className="rounded-md border border-black/10 bg-background/70 px-2 py-1 text-left hover:bg-background hover:text-foreground"
                      >
                        {`${source.fileName}${source.pageNumber ? `, page ${source.pageNumber}` : ""} - ${Math.round(source.confidenceScore * 100)}%`}
                      </button>
                    ))}
                  </div>
                )}
              </div>
            ))
          )}
          {answering && (
            <div className="inline-flex items-center gap-2 rounded-lg bg-[var(--color-mist)] px-3 py-2 text-sm text-muted-foreground">
              <Loader2 className="h-3.5 w-3.5 animate-spin" />
              Thinking
            </div>
          )}
          <div ref={messagesEndRef} />
        </div>

        <div className="border-t hairline p-3">
          <div className="flex items-end gap-2">
            <textarea
              value={question}
              onChange={(event) => setQuestion(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === "Enter" && !event.shiftKey) {
                  event.preventDefault();
                  void ask();
                }
              }}
              rows={2}
              placeholder="Ask about this project's OCR-extracted documents"
              disabled={answering}
              className="min-h-12 flex-1 resize-none rounded-md border hairline bg-background px-3 py-2 text-sm outline-none focus:ring-2 focus:ring-ring disabled:opacity-60"
            />
            <button
              type="button"
              onClick={() => void ask()}
              disabled={!question.trim() || answering}
              className="inline-flex h-10 w-10 items-center justify-center rounded-md bg-primary text-primary-foreground disabled:opacity-50"
              title="Send question"
              aria-label="Send question"
            >
              {answering ? <Loader2 className="h-4 w-4 animate-spin" /> : <Send className="h-4 w-4" />}
            </button>
          </div>
        </div>
      </section>
    </div>
  );
}
