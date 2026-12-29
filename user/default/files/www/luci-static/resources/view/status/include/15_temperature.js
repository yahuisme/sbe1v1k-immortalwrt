'use strict';
'require baseclass';
'require rpc';

var callTemperatures = rpc.declare({
	object: 'luci', method: 'getTempInfo', expect: { '': {} }
});
var callFanStatus = rpc.declare({
	object: 'luci.sbe1v1kfan', method: 'status', expect: { '': {} }
});

var tempFormat = new Intl.NumberFormat('en', { maximumFractionDigits: 1, useGrouping: false });

return baseclass.extend({
	title: _('Temperature & Fan'),

	load: function() {
		return Promise.all([
			L.resolveDefault(callTemperatures(), {}),
			L.resolveDefault(callFanStatus(), {})
		]);
	},

	render: function(data) {
		var temps = data?.[0] || {}, fan = data?.[1] || {};

		function color(value) {
			if (value < 50)
				return 'var(--success,var(--success-color-high,#15803d))';

			if (value <= 65)
				return '#eab308';

			if (value <= 75)
				return '#f97316';

			return 'var(--danger,var(--error-color-high,#b91c1c))';
		}

		function valueBox(text, tone) {
			return E('div', {
				'style':
					'font-size:20px;' +
					'line-height:1.2;' +
					'font-variant-numeric:tabular-nums;' +
					'overflow-wrap:anywhere;' +
					(tone ? 'color:' + tone + ' !important;' : '')
			}, text);
		}

		function card(label, body) {
			return E('div', {
				'style':
					'padding:16px 8px;' +
					'border:1px solid var(--hairline,var(--border-color-medium,#e0e0e0));' +
					'border-radius:10px;' +
					'text-align:center;' +
					'min-width:0;'
			}, [
				E('div', {
					'style':
						'font-size:13px;' +
						'opacity:.7;' +
						'margin-bottom:8px;' +
						'white-space:nowrap;'
				}, label),

				body
			]);
		}

		var root = E('div', { 'class': 'sbe-sensors' });

		function temperature(label, raw) {
			var valid = Number.isInteger(raw) && raw >= -40000 && raw <= 150000;
			root.appendChild(card(label, valid
				? valueBox(tempFormat.format(raw / 1000) + ' °C', color(raw / 1000))
				: valueBox('--', '')));
		}

		temperature('CPU', temps.cpu);
		temperature('SoC', fan.temp);
		temperature('10G WAN', temps.wan);
		temperature('WiFi', temps.wifi);

		var rpm = Number.isInteger(fan.rpm) && fan.rpm >= 0 && fan.rpm <= 1350000;
		var pwm = Number.isInteger(fan.pwm) && fan.pwm >= 0 && fan.pwm <= 255;
		root.appendChild(card(_('Fan speed'), valueBox(rpm ? fan.rpm + ' RPM' : '--', '')));
		root.appendChild(card(_('PWM output'), valueBox(pwm ? Math.round(fan.pwm * 100 / 255) + '%' : '--', '')));
		return E('div', { 'style': 'container-type:inline-size;' }, [
			E('style', {},
				'.sbe-sensors:not(.hidden){display:grid;gap:8px;grid-template-columns:repeat(2,minmax(0,1fr))}' +
				'@container (min-width:384px){.sbe-sensors:not(.hidden){grid-template-columns:repeat(3,minmax(0,1fr))}}' +
				'@container (min-width:808px){.sbe-sensors:not(.hidden){grid-template-columns:repeat(6,minmax(0,1fr))}}'),
			root
		]);
	}
});
