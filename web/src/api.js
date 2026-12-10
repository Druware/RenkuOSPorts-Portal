import { reactive } from 'vue'

/** Global app state: the signed-in user (`Me` from the contract) or null. */
export const store = reactive({ user: null, loaded: false })

export const PLATFORMS = ['x86', 'x86_64', 'arm64', 'riscv64']
export const STATUSES = ['Queued', 'InProgress', 'Verifying', 'AwaitingOverride', 'Succeeded', 'Failed', 'Cancelled']

export class ApiError extends Error {
  constructor(status, message) {
    super(message)
    this.status = status
  }
}

/**
 * Calls the backend API (same-origin cookie auth).
 * @param {string} path  Path below /api, e.g. "/platforms".
 * @param {{method?: string, body?: any, text?: boolean}} opts  `text` returns the body as a string.
 * @returns {Promise<any>} Parsed JSON, text, or null for an empty body (202, 204). Throws ApiError on non-2xx; a 401 also clears the user.
 */
export async function api(path, { method = 'GET', body, text = false } = {}) {
  const res = await fetch('/api' + path, {
    method,
    credentials: 'same-origin',
    headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (res.status === 401) store.user = null
  if (!res.ok) {
    let message = res.status === 429 ? 'Too many attempts, try again later.' : `${res.status} ${res.statusText}`
    try {
      const problem = await res.json()
      // Validation problems carry the useful text (e.g. password rules) under `errors`, not in the title.
      const errors = problem.errors && Object.values(problem.errors).flat().join(' ')
      message = problem.detail || errors || problem.title || message
    } catch { /* body was not problem+json; keep the status line */ }
    throw new ApiError(res.status, message)
  }
  if (text) return res.text()
  // 202 Accepted (reindex, priority recompute, ...) and 204 carry no body; res.json() would throw on it.
  const raw = await res.text()
  return raw ? JSON.parse(raw) : null
}

export async function loadMe() {
  try {
    store.user = await api('/auth/me')
  } catch {
    store.user = null
  }
  store.loaded = true
}

export const isAdmin = () => !!store.user?.roles?.includes('Admin')

export function formatBytes(n) {
  if (n == null) return '—'
  const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB']
  let i = 0
  while (n >= 1024 && i < units.length - 1) { n /= 1024; i++ }
  return `${i ? n.toFixed(1) : n} ${units[i]}`
}

export const formatDate = (iso) => (iso ? new Date(iso).toLocaleString() : '—')

/** Only allow local, path-absolute return URLs (blocks open redirects like //evil.com). */
export const safeReturnUrl = (u) => (typeof u === 'string' && u.startsWith('/') && !u.startsWith('//') && !u.startsWith('/\\') ? u : '/')
