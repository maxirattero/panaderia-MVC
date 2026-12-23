const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const vista = ruta => fs.readFileSync('Panaderia.MVC/Views/' + ruta + '.cshtml', 'utf8');

test('tienda: al volver a cero el selector queda vacío y no se envía con el pedido', () => {
    const html = vista('Tienda/Index');
    const script = html.slice(html.indexOf('function cambiarCantidadCard'), html.indexOf('const barraSeleccion'));
    const input = { value: '', disabled: true };
    const btn = { closest: () => ({ dataset: { max: '2' }, querySelector: () => input }) };
    const confirmar = {};
    const document = {
        querySelectorAll: () => [input],
        getElementById: id => id === 'confirmarSeleccion' ? confirmar : {}
    };
    const cambiar = delta => vm.runInNewContext(script + '; cambiarCantidadCard(btn, delta)', { btn, delta, document });
    cambiar(1);
    assert.equal(input.value, 1);
    assert.equal(input.disabled, false);
    assert.equal(confirmar.disabled, false);
    cambiar(1); cambiar(1);
    assert.equal(input.value, 2);
    cambiar(-1); cambiar(-1); cambiar(-1);
    assert.equal(input.value, '');
    assert.equal(input.disabled, true);
    assert.equal(confirmar.disabled, true);
});

test('pedido: cuando no quedan unidades disponibles no se precarga un cero', () => {
    const html = vista('Pedido/Create');
    const script = html.slice(html.indexOf('function actualizarLimitesStock'), html.indexOf('function clienteACosto'));
    const input = { value: '2' };
    const select = { selectedIndex: 0, options: [{ value: '1', dataset: { stock: '0' } }] };
    const fila = { querySelector: sel => ({ '.prod-select': select, '.cant-input': input, '.stock-disponible': {} })[sel] };
    vm.runInNewContext(script + '; actualizarLimitesStock()', { tbody: { querySelectorAll: () => [fila] } });
    assert.equal(input.max, 0);
    assert.equal(input.value, '');
});
