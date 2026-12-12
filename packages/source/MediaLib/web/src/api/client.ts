export interface ApiError {
  errorClass: string
  message: string
  traceId?: string
  retryable?: boolean
}

export class ApiFailure extends Error {
  errorClass: string
  retryable: boolean
  constructor(e: ApiError) {
    super(e.message)
    this.errorClass = e.errorClass
    this.retryable = !!e.retryable
  }
}

async function parse(res: Response) {
  const text = await res.text()
  let body: any = null
  try { body = text ? JSON.parse(text) : null } catch { body = text }
  if (!res.ok) throw new ApiFailure(body && body.errorClass ? body : { errorClass: 'E-NET', message: `请求失败（${res.status}）` })
  return body && body.data !== undefined ? body.data : body
}

export const api = {
  async get<T = any>(url: string): Promise<T> { return parse(await fetch(url, { credentials: 'same-origin' })) },
  async post<T = any>(url: string, data?: any): Promise<T> {
    return parse(await fetch(url, {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: data === undefined ? undefined : JSON.stringify(data)
    }))
  },
  async put<T = any>(url: string, data: any): Promise<T> {
    return parse(await fetch(url, {
      method: 'PUT', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data)
    }))
  },
  async patch<T = any>(url: string, data: any): Promise<T> {
    return parse(await fetch(url, {
      method: 'PATCH', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data)
    }))
  },
  async del<T = any>(url: string): Promise<T> {
    return parse(await fetch(url, { method: 'DELETE', credentials: 'same-origin' }))
  }
}
