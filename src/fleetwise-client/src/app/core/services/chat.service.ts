import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { ApiService } from './api.service';
import {
    ChatMessage,
    ChatRequest,
    ChatResponse,
    ChatStreamEvent,
} from '../models/chat-message.model';
import { environment } from '../../../environments/environment';

/**
 * Reverses the server-side SSE escape (ChatController.Stream) in a single
 * pass. Sequential `.replace()` calls cannot decode this correctly in any
 * order: decoding `\n` first corrupts an escaped backslash followed by `n`
 * (the model emitting a literal `\n` in a code block), and decoding `\\`
 * first re-exposes `\n` pairs that were never a newline.
 */
function unescapeSseData(data: string): string {
    return data.replace(/\\(\\|n|r)/g, (_, code: string) =>
        code === 'n' ? '\n' : code === 'r' ? '\r' : '\\'
    );
}

@Injectable({ providedIn: 'root' })
export class ChatService {
    private api = inject(ApiService);

    messages: ChatMessage[] = [];
    conversationId = crypto.randomUUID();

    sendMessage(request: ChatRequest): Observable<ChatResponse> {
        return this.api.post<ChatResponse>('/chat', request);
    }

    streamMessage(request: ChatRequest): Observable<ChatStreamEvent> {
        return new Observable<ChatStreamEvent>((subscriber) => {
            const controller = new AbortController();

            fetch(`${environment.apiUrl}/chat/stream`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(request),
                signal: controller.signal,
            })
                .then(async (response) => {
                    if (!response.ok) {
                        subscriber.error(new Error(`Request failed: HTTP ${response.status}`));
                        return;
                    }

                    const reader = response.body?.getReader();
                    if (!reader) {
                        subscriber.error(new Error('No response body'));
                        return;
                    }

                    const decoder = new TextDecoder();
                    let buffer = '';
                    // Name set by the most recent `event:` line; applies to the
                    // next `data:` line, then resets (unnamed events are text).
                    let eventName = '';

                    while (true) {
                        const { done, value } = await reader.read();
                        if (done) break;

                        buffer += decoder.decode(value, { stream: true });
                        const lines = buffer.split('\n');
                        buffer = lines.pop()!;

                        for (const line of lines) {
                            if (line.startsWith('event: ')) {
                                eventName = line.slice(7);
                                continue;
                            }
                            if (!line.startsWith('data: ')) continue;
                            const data = line.slice(6);
                            if (data === '[DONE]') {
                                subscriber.complete();
                                return;
                            }
                            if (eventName === 'functions') {
                                subscriber.next({ functionsUsed: JSON.parse(data) as string[] });
                                eventName = '';
                                continue;
                            }
                            subscriber.next({ text: unescapeSseData(data) });
                        }
                    }

                    subscriber.complete();
                })
                .catch((err) => {
                    if (err.name !== 'AbortError') {
                        subscriber.error(err);
                    }
                });

            return () => controller.abort();
        });
    }
}
