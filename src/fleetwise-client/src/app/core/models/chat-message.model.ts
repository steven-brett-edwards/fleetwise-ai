export interface ChatMessage {
    role: 'user' | 'assistant';
    content: string;
    timestamp: Date;
    functionsUsed?: string[];
}

export interface ChatRequest {
    message: string;
    conversationId?: string;
}

export interface ChatResponse {
    response: string;
    conversationId: string;
    functionsUsed: string[];
}

/**
 * One event from the streaming chat endpoint: either a text chunk or the
 * end-of-turn list of kernel functions the LLM called (sent by the server
 * as a named `functions` SSE event).
 */
export type ChatStreamEvent = { text: string } | { functionsUsed: string[] };
