const $ = id => document.getElementById(id);
const money = v => Number(v).toLocaleString('es-EC', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const escapeHtml = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
let customers = [], accounts = [];
// ================ Aqui se aplico Gestion de errores en el cliente: formato uniforme + requestId ================
async function raw(path, method = 'GET', body, key = $('api-key').value.trim()) {
    const headers = { 'Content-Type': 'application/json', 'X-Operator': $('operator').value };
    if (key) headers['X-Api-Key'] = key;
    const r = await fetch('/api/' + path, { method, headers, body: body === undefined ? undefined : (typeof body === 'string' ? body : JSON.stringify(body)) });
    let data = null; try { data = await r.json(); } catch { data = null; }
    return { status: r.status, ok: r.ok, requestId: r.headers.get('X-Request-Id'), retryAfter: r.headers.get('Retry-After'), body: data };
}
class ApiError extends Error { constructor(res) { const b = res.body || {}; super(`${b.message || 'El servicio no respondió.'} [HTTP ${res.status} · ${b.code || 'SIN_CODIGO'} · ${b.requestId || res.requestId || '-'}]`); this.response = res; } }
async function api(path, method = 'GET', body) { const res = await raw(path, method, body); if (!res.ok) throw new ApiError(res); return res.body; }
function notice(message, error = false) { $('notice').textContent = message; $('notice').classList.toggle('error', error); $('notice').hidden = false; }
async function busy(button, work) { button.disabled = true; try { await work(); } catch (e) { notice(e.message, true); } finally { button.disabled = false; } }
function show(page) { document.querySelectorAll('.page').forEach(p => p.hidden = p.id !== page); document.querySelectorAll('nav button').forEach(b => b.classList.toggle('active', b.dataset.page === page)); location.hash = page; if (page === 'laboratorio') refreshCircuit().catch(e => notice(e.message, true)); }
document.querySelectorAll('[data-page]').forEach(b => b.onclick = () => show(b.dataset.page)); document.querySelectorAll('[data-goto]').forEach(b => b.onclick = () => show(b.dataset.goto));
function table(headers, rows) { return '<table><thead><tr>' + headers.map(h => '<th>' + escapeHtml(h) + '</th>').join('') + '</tr></thead><tbody>' + rows.map(row => '<tr>' + row.map(cell => '<td>' + cell + '</td>').join('') + '</tr>').join('') + (rows.length ? '' : '<tr><td colspan="' + headers.length + '">Sin registros</td></tr>') + '</tbody></table>'; }
function renderCustomers() { let q = $('search').value.toLowerCase(); $('customers').innerHTML = table(['ID', 'Cliente', 'Correo', 'Ciudad', 'Acciones'], customers.filter(c => [c.first_name, c.last_name, c.email, c.city].join(' ').toLowerCase().includes(q)).map(c => [c.customer_id, escapeHtml(c.first_name + ' ' + c.last_name), escapeHtml(c.email), escapeHtml(c.city), `<button data-edit="${c.customer_id}">Editar</button><button class="danger" data-delete="${c.customer_id}">Eliminar</button>`])); }
async function refresh() { const [summary, c, a, t, l] = await Promise.all(['dashboard', 'customers', 'accounts', 'transactions', 'loans'].map(p => api(p))); customers = c; accounts = a; const s = summary[0]; $('stats').innerHTML = [['Clientes activos', s.customers], ['Cuentas', s.accounts], ['Saldo total', money(s.total_balance)], ['Movimientos', s.transactions]].map(([k, v]) => '<article class="stat"><p>' + k + '</p><strong>' + escapeHtml(v) + '</strong></article>').join(''); renderCustomers(); $('accounts').innerHTML = table(['ID', 'Número de cuenta', 'Cliente', 'Saldo', 'Estado'], a.map(x => [x.account_id, escapeHtml(x.account_number), escapeHtml(x.customer), money(x.balance), escapeHtml(x.status)])); $('transactions').innerHTML = table(['Movimiento', 'Origen', 'Destino', 'Tipo', 'Monto', 'Fecha'], t.map(x => [x.transaction_id, x.account_id, x.destination_account_id ?? '—', escapeHtml(x.transaction_type), money(x.amount), escapeHtml(new Date(x.transaction_time).toLocaleString('es-EC'))])); $('loans').innerHTML = table(['Préstamo', 'Cliente', 'Monto inicial', 'Saldo pendiente', 'Estado', 'Pagos'], l.map(x => [x.loan_id, x.customer_id, money(x.loan_amount), money(x.remaining_balance), escapeHtml(x.status), x.payments])); $('recent').innerHTML = t.slice(0, 4).map(x => '<div class="recent-row"><span class="recent-icon">↗</span><div><p>' + escapeHtml(x.transaction_type) + '</p><small>Movimiento #' + x.transaction_id + ' · Cuenta ' + x.account_id + '</small></div><strong>' + money(x.amount) + '</strong></div>').join(''); const options = a.filter(x => x.status === 'Active').map(x => `<option value="${x.account_id}">${escapeHtml(x.account_number)} · ${escapeHtml(x.customer)} · ${money(x.balance)}</option>`).join(''); for (const id of ['from', 'to']) { const prev = $(id).value; $(id).innerHTML = options; if (prev) $(id).value = prev; } if ($('to').value === $('from').value && $('to').options.length > 1) $('to').selectedIndex = 1; }
$('search').oninput = renderCustomers;
function openCustomer(customer) { $('customer-error').textContent = ''; $('customer-title').textContent = customer ? 'Editar cliente' : 'Nuevo cliente'; $('customer-id').value = customer?.customer_id ?? ''; $('first-name').value = customer?.first_name ?? ''; $('last-name').value = customer?.last_name ?? ''; $('email').value = customer?.email ?? ''; $('city').value = customer?.city ?? ''; $('customer-dialog').showModal(); $('first-name').focus(); }
$('new-customer').onclick = () => openCustomer(); $('close-dialog').onclick = () => $('customer-dialog').close();
$('customers').onclick = e => { let edit = e.target.closest('[data-edit]'), del = e.target.closest('[data-delete]'); if (edit) openCustomer(customers.find(c => c.customer_id === Number(edit.dataset.edit))); if (del && confirm('¿Eliminar lógicamente este cliente? Sus cuentas e historial se conservan.')) busy(del, async () => { await api('customers/' + del.dataset.delete, 'DELETE'); notice('Cliente eliminado lógicamente'); await refresh(); }); };
$('customer-form').onsubmit = async e => { e.preventDefault(); const button = e.submitter; button.disabled = true; try { const id = $('customer-id').value; await api('customers' + (id ? '/' + id : ''), id ? 'PUT' : 'POST', { firstName: $('first-name').value, lastName: $('last-name').value, email: $('email').value, city: $('city').value }); $('customer-dialog').close(); notice(id ? 'Cliente actualizado' : 'Cliente creado'); await refresh(); } catch (e) { $('customer-error').textContent = e.message; } finally { button.disabled = false; } };
$('transfer-form').onsubmit = e => { e.preventDefault(); busy(e.submitter, async () => { try { const result = await api('transfers', 'POST', { fromAccountId: Number($('from').value), toAccountId: Number($('to').value), amount: Number($('amount').value), simulateError: $('simulate').checked, simulateConstraintViolation: $('simulate-fk').checked }); $('transfer-state').textContent = 'Transferencia confirmada'; $('transfer-result').textContent = JSON.stringify(result, null, 2); notice('COMMIT exitoso. Ambos saldos y el movimiento se confirmaron.'); } catch (e) { $('transfer-state').textContent = 'Operación no confirmada'; $('transfer-result').textContent = e.response ? JSON.stringify(e.response.body, null, 2) : e.message; notice(e.message, true); } await refresh(); await refreshCircuit(); }); };
async function refreshCircuit() { const [c, p] = await Promise.all([api('circuit'), api('provider')]); $('circuit-badge').textContent = c.state; $('circuit-result').textContent = JSON.stringify({ ...c, provider: p }, null, 2); }
$('concurrency').onclick = e => busy(e.target, async () => { const result = await api('demo/concurrency', 'POST'); $('concurrency-result').textContent = JSON.stringify(result, null, 2); await refresh(); await refreshCircuit(); });
$('fail-provider').onclick = e => busy(e.target, async () => { await api('provider/mode/' + $('provider-mode').value, 'POST'); notice('Proveedor en modo ' + $('provider-mode').value + '. Envía transferencias para observar 502/503/504 y la apertura del circuito.'); await refreshCircuit(); });
$('recover-provider').onclick = e => busy(e.target, async () => { await api('provider/mode/ok', 'POST'); notice('Proveedor recuperado. Si el circuito está OPEN, espera 10 segundos o reinícialo.'); await refreshCircuit(); });
$('refresh-circuit').onclick = e => busy(e.target, refreshCircuit); for (const id of ['refresh-home', 'refresh-accounts', 'refresh-transactions']) $(id).onclick = e => busy(e.target, refresh);
$('today').textContent = new Date().toLocaleDateString('es-EC', { day: 'numeric', month: 'long', year: 'numeric' }); show(['inicio', 'clientes', 'cuentas', 'transferencias', 'laboratorio'].includes(location.hash.slice(1)) ? location.hash.slice(1) : 'inicio'); try { $('api-key').value = sessionStorage.getItem('apiKey') || ''; } catch { }
$('api-key').onchange = () => { try { sessionStorage.setItem('apiKey', $('api-key').value.trim()); } catch { } refresh().catch(e => notice(e.message, true)); };
refresh().catch(e => notice(e.response?.status === 401 ? 'Ingrese una clave API válida (ver .env o la salida de Preparar.ps1). ' + e.message : 'No se pudo cargar la información. ' + e.message, true));

$('reset-circuit').onclick = e => busy(e.target, async () => { await api('circuit/reset', 'POST'); notice('Circuit Breaker reiniciado a CLOSED.'); await refreshCircuit(); });

// ================ Aqui se aplico Matriz de escenarios HTTP: cada boton reproduce un codigo con una solicitud real ================
function activePair() {
    const active = accounts.filter(a => a.status === 'Active' && Number(a.balance) >= 1);
    if (active.length < 2) throw new Error('Se necesitan dos cuentas activas con saldo. Actualice los datos.');
    return [active[0], active[1]];
}
async function viaProvider(mode) {
    await api('circuit/reset', 'POST');
    await api('provider/mode/' + mode, 'POST');
    try { const [a, b] = activePair(); return await raw('transfers', 'POST', { fromAccountId: a.account_id, toAccountId: b.account_id, amount: 0.01 }); }
    finally { await api('provider/mode/ok', 'POST'); await api('circuit/reset', 'POST'); }
}
const scenarios = {
    400: () => raw('customers', 'POST', { firstName: '', lastName: 'Pérez', email: 'no-es-correo', city: '123' }),
    401: () => raw('accounts', 'GET', undefined, ''),
    403: () => raw('transfers', 'POST', { fromAccountId: 1, toAccountId: 2, amount: 1 }, $('auditor-key').value.trim() || 'sin-clave-auditor'),
    404: () => raw('customers/999999'),
    409: () => { const existing = customers[0]; if (!existing) throw new Error('No hay clientes cargados.'); return raw('customers', 'POST', { firstName: 'Duplicado', lastName: 'Correo', email: existing.email, city: 'Quito' }); },
    429: async () => { let last; for (let i = 0; i < 30; i++) { last = await raw('transfers', 'POST', { fromAccountId: 1, toAccountId: 1, amount: 0 }); if (last.status === 429) break; } return last; },
    500: () => raw('demo/unexpected-error'),
    502: () => viaProvider('invalid'),
    503: () => viaProvider('fail'),
    504: () => viaProvider('slow')
};
document.querySelectorAll('[data-scenario]').forEach(button => button.onclick = () => busy(button, async () => {
    const code = button.dataset.scenario;
    $('scenario-result').textContent = 'Ejecutando escenario ' + code + '...';
    const res = await scenarios[code]();
    const okCode = String(res.status) === code;
    $('scenario-state').textContent = (okCode ? '✔ ' : '✘ ') + 'Esperado ' + code + ' · Obtenido ' + res.status;
    $('scenario-result').textContent = JSON.stringify({ httpStatus: res.status, headerRequestId: res.requestId, retryAfter: res.retryAfter, body: res.body }, null, 2);
    await refreshCircuit().catch(() => { });
}));
