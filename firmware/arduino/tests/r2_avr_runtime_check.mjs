import fs from 'node:fs';
import { execFileSync } from 'node:child_process';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
// Optional explicit module path supports an isolated developer installation.
const loaded = process.env.AVR8JS_MODULE
  ? await import(pathToFileURL(resolve(process.env.AVR8JS_MODULE)).href)
  : await import('avr8js');
const {CPU, avrInstruction, AVRIOPort, portBConfig, portCConfig, portDConfig,
  AVRTimer, timer0Config, timer1Config, timer2Config, AVRUSART, usart0Config} = loaded.default ?? loaded;
const elf = resolve(process.argv[2]);
const bin = resolve(process.argv[3] ?? elf.replace(/\.elf$/i, '.bin'));
const baseline = process.argv.includes('--baseline');
const image = fs.readFileSync(bin);
const symbols = execFileSync(process.env.AVR_NM ?? 'avr-nm', ['-n', elf], {encoding:'utf8'});
const heapEnd = parseInt(symbols.match(/^([0-9a-f]+) . __bss_end\r?$/m)[1],16)-0x800000;
const prog = new Uint16Array(16384); new Uint8Array(prog.buffer).set(image);
const cpu = new CPU(prog, 2048);
const portB = new AVRIOPort(cpu, portBConfig), portC = new AVRIOPort(cpu, portCConfig), portD = new AVRIOPort(cpu, portDConfig);
new AVRTimer(cpu, timer0Config); new AVRTimer(cpu, timer1Config); new AVRTimer(cpu, timer2Config);
const uart = new AVRUSART(cpu, usart0Config, 16000000);
portD.setPin(4, true); portB.setPin(2, true); portB.setPin(4, true);
let minSP = 2303, totalInstructions = 0, line = '', maxLine = 0;
let phase = 'startup'; const phaseSP = {};
// SPH/SPL are written separately with IRQs masked by avr-gcc. Do not count
// the mixed intermediate register value as an allocated stack frame.
let spUpdating = false;
cpu.writeHooks[0x5e] = () => { spUpdating = true; return false; };
cpu.writeHooks[0x5d] = () => { spUpdating = false; return false; };
const replies = [], pulseStarts = [-1, -1], pulses = [[], []];
uart.onByteTransmit = value => {
  line += String.fromCharCode(value);
  if (value === 10) {
    maxLine = Math.max(maxLine, Buffer.byteLength(line, 'latin1'));
    try { replies.push(JSON.parse(line)); } catch { throw Error('Invalid UART JSON: ' + line); }
    line = '';
  }
};
portC.addListener((value, old) => {
  for (let pin = 0; pin < 2; pin++) {
    if ((value & (1 << pin)) && !(old & (1 << pin))) pulseStarts[pin] = cpu.cycles;
    if (!(value & (1 << pin)) && (old & (1 << pin)) && pulseStarts[pin] >= 0 && pulses[pin].length < 8)
      pulses[pin].push((cpu.cycles - pulseStarts[pin]) / 16);
  }
});
function run(cycles) {
  const stop = cpu.cycles + cycles;
  while (cpu.cycles < stop) {
    avrInstruction(cpu); cpu.tick(); totalInstructions++;
    if (cpu.SP > 0 && !spUpdating) {
      minSP = Math.min(minSP, cpu.SP);
      phaseSP[phase] = Math.min(phaseSP[phase] ?? 2303, cpu.SP);
    }
  }
}
function send(request, final = 'DONE', label = request.cmd) {
  phase = label;
  const wire = JSON.stringify(request) + '\n', offset = replies.length;
  for (const byte of Buffer.from(wire)) {
    while (!uart.writeByte(byte)) run(100);
    run(1600);
  }
  const limit = cpu.cycles + 16000000;
  while (!replies.slice(offset).some(r => (r.cmdId === null && r.status === 'ERR') ||
      (r.cmdId === request.cmdId && (r.type === 'STATE' || r.status === final || r.status === 'ERR')))) {
    if (cpu.cycles >= limit) throw Error('UART timeout: ' + request.cmdId + ' ' + request.cmd + ' replies=' + JSON.stringify(replies.slice(-3)));
    run(1000);
  }
  const result = replies.slice(offset).filter(r => r.cmdId === request.cmdId ||
      (r.cmdId === null && r.status === 'ERR')).at(-1);
  if (final !== 'ANY' && (request.cmd === 'STATE?' ? result?.type !== 'STATE' : result?.status !== final))
    throw Error('Unexpected reply for ' + request.cmd + ': ' + JSON.stringify(result));
  return result;
}
run(160000);  // Startup, interrupts and Serial initialization.
const canaryTop = cpu.SP - 32;
cpu.data.fill(0xa5, heapEnd, canaryTop);
const initialPulses = pulses.map(p => p.length);
const id = ch => ch.repeat(64);
send({ cmdId: id('r'), cmd: 'APPLY_RECIPE', lotNo: 'L'.repeat(48), recipeId: 2147483647,
  recipeVersion: 2147483647, params: { belt_speed_mm_s: 60 } });
send({ cmdId: 'main', cmd: 'MAIN_RUN' });
send({ cmdId: id('o'), cmd: 'AUX_CLAMP_OPEN' }, 'ACK');
const firstMoveAt = cpu.cycles;
while (cpu.cycles - firstMoveAt < 32000000) send({ cmdId: id('q'), cmd: 'STATE?', targetCmdId: id('o') });
run(20000000);  // Await the final completion before starting another exchange.
send({ cmdId: id('f'), cmd: 'FEED' }, 'ACK');
portD.setPin(4, false); run(160000); portD.setPin(4, true); run(160000);
send({ cmdId: id('c'), cmd: 'AUX_CLAMP_CLOSE' }, 'ACK');
const secondMoveAt = cpu.cycles;
while (cpu.cycles - secondMoveAt < 32000000) send({ cmdId: id('q'), cmd: 'STATE?', targetCmdId: id('f') });
run(52000000);  // Complete clamp and FEED, retaining both final responses.
send({ cmdId: 'st', cmd: 'AUX_CLAMP_STOP' });
send({ cmdId: 'main-stop', cmd: 'MAIN_STOP' });
send({ cmdId: id('r'), cmd: 'APPLY_RECIPE', lotNo: 'L'.repeat(48), recipeId: 2147483647,
  recipeVersion: 2147483647, params: { belt_speed_mm_s: 60 } });
send({ cmdId: 'reopen', cmd: 'AUX_CLAMP_OPEN' }, 'ACK'); run(52000000);
send({ cmdId: 'all-main', cmd: 'MAIN_RUN' }); send({ cmdId: 'all-aux', cmd: 'AUX_RUN' });
// Maximum-depth, malformed, oversized and escape-heavy requests cover parser
// failure paths as well as the seven-member maximum valid recipe.
for (const request of [
  {cmdId: 'nested', cmd: 'APPLY_RECIPE', a: {b: {c: {d: 1}}}},
  {cmdId: 'nomem', cmd: 'STATE?', a:1,b:2,c:3,d:4,e:5,f:6,g:7,h:8},
  {cmdId: 'long', cmd: 'STATE?', padding: 'p'.repeat(350)},
  {cmdId: '\x01'.repeat(32) + 's'.repeat(32), cmd: 'STATE?'},
]) send(request, 'ANY', 'invalid-' + request.cmdId);
run(160000);
const report = { elf, flashBytes: image.length, staticRam: heapEnd - 256, minSP,
  minStackHeapGap: minSP - heapEnd + 1, maxStateOrReplyBytesIncludingLF: maxLine,
  uartReplies: replies.length, initialPulses, firstPulseUs: pulses.map(p => p.slice(0, 4)),
  phaseStackHeapGap: Object.fromEntries(Object.entries(phaseSP).map(([k, v]) => [k, v - heapEnd + 1])),
  totalInstructions, elapsedSimMs: cpu.cycles / 16000 };
let canary = heapEnd; while (canary < canaryTop && cpu.data[canary] === 0xa5) canary++;
report.untouchedCanaryBytes = canary - heapEnd;
report.minimumFreeRamBytes = Math.min(report.minStackHeapGap, report.untouchedCanaryBytes);
if (!baseline) {
  if (report.minimumFreeRamBytes < 256) throw Error('Insufficient measured SRAM margin');
  if (report.initialPulses.some(n => n !== 0)) throw Error('Automatic startup servo pulse');
  const expected = [1245, 1142];
  if (report.firstPulseUs.some((values,i) => values.length < 4 ||
      values.some(value => Math.abs(value - expected[i]) > 20)))
    throw Error('First OPEN included an opposite-direction pulse');
  if (report.maxStateOrReplyBytesIncludingLF > 1024 || report.uartReplies < 70)
    throw Error('Missing or overlong UART reply');
}
fs.writeFileSync(elf.replace(/\.elf$/i, '-runtime.json'), JSON.stringify(report, null, 2));
console.log(JSON.stringify(report));
