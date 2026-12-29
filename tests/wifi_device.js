// Extract the real class from both LuCI source and the minified firmware.
'use strict';
const assert = require('node:assert/strict');

module.exports = function wifiDevice(network) {
    const start = network.search(/\bWifiDevice\s*=\s*baseclass\.extend\(/);
    const next = network.search(/\bWifiNetwork\s*=\s*baseclass\.extend\(/);
    const end = network.lastIndexOf('});', next);
    assert(start >= 0 && end > start && next > end, 'Missing WifiDevice class boundaries');
    return network.slice(start, end + 3);
};
