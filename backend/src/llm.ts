import OpenAI from 'openai'

export interface ChatMessage { role: 'system' | 'user' | 'assistant'; content: string }

export interface ChatLLM {
  /** 返答の文字列を少しずつ返す。signal で止める。 */
  stream(messages: ChatMessage[], signal: AbortSignal): AsyncIterable<string>
}

export interface OpenAICompatibleOptions {
  baseURL: string
  model: string
  apiKey?: string
  maxTokens?: number
  timeoutMs?: number
}

/** OpenAI 互換 API（既定は llm-gateway）。stream: true が使えることが条件。 */
export class OpenAICompatibleLLM implements ChatLLM {
  #client: OpenAI
  #model: string
  #maxTokens: number

  constructor(o: OpenAICompatibleOptions) {
    // キーが不要な接続先でも SDK は空文字を嫌うので、ダミーを入れる
    this.#client = new OpenAI({ baseURL: o.baseURL, apiKey: o.apiKey || 'unused', timeout: o.timeoutMs ?? 60_000, maxRetries: 0 })
    this.#model = o.model
    this.#maxTokens = o.maxTokens ?? 400
  }

  async *stream(messages: ChatMessage[], signal: AbortSignal): AsyncIterable<string> {
    const stream = await this.#client.chat.completions.create(
      { model: this.#model, messages, stream: true, max_tokens: this.#maxTokens },
      { signal },
    )
    for await (const chunk of stream) {
      const text = chunk.choices[0]?.delta?.content
      if (text) yield text
    }
  }
}
