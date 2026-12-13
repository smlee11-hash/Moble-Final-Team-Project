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
const image = fs.readFileSync(bin);
const symbols = execFileSync(process.env.AVR_NM ?? 'avr-nm', ['-n', elf], {encoding:'utf8'});
const heapEnd = parseInt(symbols.match(/^([0-9a-f]+) . __bss_end\r?$/m)[1],16)-0x800000;
const prog = new Uint16Array(16384); new Uint8Array(prog.buffer).set(image);
const cpu = new CPU(prog, 2048);
const portB = new AVRIOPort(cpu, portBConfig), portC = new AVRIOPort(cpu, portCConfig), portD = new AVRIOPort(cpu, portDConfig);
new AVRTimer(cpu, timer0Config); new AVRTimer(cpu, timer1Config); new AVRTimer(cpu, timer2Config);
const uart = new AVRUSART(cpu, usart0Config, 16000000);
// Older avr8js USART hooks clear pending RX when Arduino only changes UDRIE,
// or erase read-only UCSRA flags while clearing TXC. Real AVR preserves RX in
// both cases. Preserve it here so simultaneous TX/RX tests model the chip.
const writeUcsra = cpu.writeHooks[usart0Config.UCSRA];
cpu.writeHooks[usart0Config.UCSRA] = (value, oldValue, ...args) => {
  const result = writeUcsra(value, oldValue, ...args);
  cpu.data[usart0Config.UCSRA] |= oldValue & 0xbc; // RXC, UDRE, FE, DOR, UPE
  return result;
};
const writeUcsrb = cpu.writeHooks[usart0Config.UCSRB];
cpu.writeHooks[usart0Config.UCSRB] = (value, oldValue, ...args) => {
  const pendingRx = cpu.data[usart0Config.UCSRA] & 0x80;
  const result = writeUcsrb(value, oldValue, ...args);
  if (pendingRx && (value & 0x10)) cpu.setInterruptFlag(uart.RXC);
  return result;
};
const eeprom = new Uint8Array(1024).fill(255);
cpu.writeHooks[0x3f] = value => {
  const address = cpu.data[0x41] | (cpu.data[0x42] << 8);
  if (value & 2) eeprom[address] = cpu.data[0x40];
  if (value & 1) cpu.data[0x40] = eeprom[address];
  cpu.data[0x3f] = value & ~3;
  return true;
};
portC.setPin(2, false);
portD.setPin(4, true); portB.setPin(2, true); portB.setPin(4, true);
let minSP = 2303, totalInstructions = 0, line = '', maxLine = 0;
let phase = 'startup'; const phaseSP = {};
let injectStopAt = null, injectedStopAt = null, cutOutputsAt = null;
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
    if (injectStopAt !== null && injectedStopAt === null && cpu.cycles >= injectStopAt) {
      injectedStopAt = cpu.cycles; portC.setPin(2, true);
    }
    avrInstruction(cpu);
    // avr8js can dispatch a pending IRQ between gcc's SPH/SREG/SPL writes,
    // creating a stack address the real AVR never uses for that interrupt.
    // Complete this short stack update before dispatching IRQs. Keep clock
    // events running, and restore SREG so firmware sees its original flags.
    // https://avrdudes.github.io/avr-libc/avr-libc-user-manual/FAQ.html
    const sreg = cpu.SREG;
    if (spUpdating) cpu.data[0x5f] &= ~0x80;
    cpu.tick();
    if (spUpdating) cpu.data[0x5f] = sreg;
    totalInstructions++;
    if (injectedStopAt !== null && cutOutputsAt === null && !(cpu.data[0x6f] & 2) &&
        !(cpu.data[0x44] & 32) && !(cpu.data[0x2b] & 96) && !(cpu.data[0x25] & 10))
      cutOutputsAt = cpu.cycles;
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
      (r.cmdId === request.cmdId && (r.type === 'STATE' || r.type === 'STOP_STATE' || r.type === 'LCD_SESSION' || r.status === final || r.status === 'ERR')))) {
    if (cpu.cycles >= limit) throw Error('UART timeout: ' + request.cmdId + ' ' + request.cmd + ' replies=' + JSON.stringify(replies.slice(-3)));
    run(1000);
  }
  const result = replies.slice(offset).filter(r => r.cmdId === request.cmdId ||
      (r.cmdId === null && r.status === 'ERR')).at(-1);
  if (final !== 'ANY' && (request.cmd === 'STATE?' ? result?.type !== 'STATE' : request.cmd === 'SOFTWARE_STOP_STATE?' ? result?.type !== 'STOP_STATE' : request.cmd === 'LCD_SESSION?' ? result?.type !== 'LCD_SESSION' : result?.status !== final))
    throw Error('Unexpected reply, RAM gap=' + (minSP - heapEnd + 1) +
      ', phase=' + phase + ': ' + JSON.stringify(result));
  return result;
}
run(1600000);  // Include boot generation and the locked-start notification.
const boot = replies.find(r => r.type === 'STOP_BUTTON');
if (!boot?.stopLocked) throw Error('Missing locked boot');
send({cmdId:'boot-unlock',cmd:'SOFTWARE_STOP_RESET',stopToken:boot.stopToken});
const canaryTop = cpu.SP - 32;
cpu.data.fill(0xa5, heapEnd, canaryTop);
const initialPulses = pulses.map(p => p.length);
const id = ch => ch.repeat(64);
let querySequence = 0;
const queryId = () => String(++querySequence).padStart(64, 'q');
send({ cmdId: id('r'), cmd: 'APPLY_RECIPE', lotNo: 'L'.repeat(48), recipeId: 2147483647,
  recipeVersion: 2147483647, params: { belt_speed_mm_s: 60 } });
send({ cmdId: 'main', cmd: 'MAIN_RUN' });
send({ cmdId: id('o'), cmd: 'AUX_CLAMP_OPEN' }, 'ACK');
const firstMoveAt = cpu.cycles;
while (cpu.cycles - firstMoveAt < 32000000) send({ cmdId: queryId(), cmd: 'STATE?', targetCmdId: id('o') });
run(48000000);  // Await the final completion before starting another exchange.
send({ cmdId: id('f'), cmd: 'FEED' }, 'ACK');
portD.setPin(4, false); run(160000); portD.setPin(4, true); run(160000);
send({ cmdId: id('c'), cmd: 'AUX_CLAMP_CLOSE' }, 'ACK');
const secondMoveAt = cpu.cycles;
while (cpu.cycles - secondMoveAt < 32000000) send({ cmdId: queryId(), cmd: 'STATE?', targetCmdId: id('f') });
run(52000000);  // Complete clamp and FEED, retaining both final responses.
send({ cmdId: 'st', cmd: 'AUX_CLAMP_STOP' });
send({ cmdId: 'main-stop', cmd: 'MAIN_STOP' });
// Exercise manual requests in the real AVR image, including their deepest
// receipt/JSON call paths and 64-byte IDs. No physical device is connected.
const manualSpeed = send({cmdId: id('s'), cmd: 'MAIN_SET_SPEED', params: {belt_speed_mm_s: 25}});
if (manualSpeed.belt !== 'MAIN' || manualSpeed.pulseOutput !== false || manualSpeed.belt_speed_mm_s !== 25)
  throw Error('Manual speed completion differs from R1');
for (const [cmd, ch, position, output, duration] of [
  ['PUSHER_EXTEND', 'e', 'EXTENDED', 8, 2250],
  ['PUSHER_RETRACT', 't', 'RETRACTED', 2, 2450],
]) {
  send({cmdId: id(ch), cmd}, 'ACK');
  if ((cpu.data[0x25] & 10) !== output) throw Error('Manual pusher output direction');
  const started = cpu.cycles;
  const replay = send({cmdId: id(ch), cmd}, 'ACK');
  if (replay.status !== 'ACK') throw Error('Running manual replay');
  while (!replies.some(r => r.cmdId === id(ch) && r.status === 'DONE')) {
    if (cpu.cycles - started > (duration + 500) * 16000) throw Error('Manual pusher timeout');
    send({cmdId: queryId(), cmd: 'STATE?', targetCmdId: id(ch)});
  }
  if ((cpu.cycles - started) / 16000 < duration - 50) throw Error('Manual motion finished early');
  const done = replies.find(r => r.cmdId === id(ch) && r.status === 'DONE');
  const state = send({cmdId: 'manual-state-' + ch, cmd: 'STATE?', targetCmdId: id(ch)});
  if (done.pusherPosition !== position || done.positionBasis !== 'ESTIMATED' || done.pusherOutput !== false ||
      state.activeCmdId !== null || state.pusherOutput || state.targetStatus !== 'DONE' ||
      state.returnState !== (position === 'EXTENDED' ? 'UNKNOWN' : 'ESTIMATED') || (cpu.data[0x25] & 10))
    throw Error('Manual pusher completion/fresh STATE differs from R1');
}
send({ cmdId: id('r'), cmd: 'APPLY_RECIPE', lotNo: 'L'.repeat(48), recipeId: 2147483647,
  recipeVersion: 2147483647, params: { belt_speed_mm_s: 60 } });
send({ cmdId: 'reopen', cmd: 'AUX_CLAMP_OPEN' }, 'ACK'); run(80000000);
send({ cmdId: 'all-main', cmd: 'MAIN_RUN' }); send({ cmdId: 'all-aux', cmd: 'AUX_RUN' });
// Maximum-depth, malformed, oversized and escape-heavy requests cover parser
// failure paths as well as the seven-member maximum valid recipe.
for (const request of [
  {cmdId: 'nested', cmd: 'APPLY_RECIPE', a: {b: {c: {d: 1}}}},
  {cmdId: 'nomem', cmd: 'STATE?', a:1,b:2,c:3,d:4,e:5,f:6,g:7,h:8},
  {cmdId: 'long', cmd: 'STATE?', padding: 'p'.repeat(350)},
  {cmdId: '\x01'.repeat(32) + 's'.repeat(32), cmd: 'STATE?'},
]) send(request, 'ANY', 'invalid-' + request.cmdId);
// A real AVR pin-change IRQ must cut all motor outputs even while the
// foreground is in hd44780/Wire initialization with a nonresponding I2C bus.
send({cmdId:'irq-feed',cmd:'FEED'}, 'ACK');
const faultId = 'lcd-irq';
const lcdSession = send({cmdId:'lcd-session',cmd:'LCD_SESSION?'});
if (lcdSession.type !== 'LCD_SESSION' || !lcdSession.lcdSessionId) throw Error('Missing LCD session');
phase = 'lcd-i2c-fault-and-stop';
const faultOffset = replies.length;
for (const b of Buffer.from(JSON.stringify({cmdId:faultId,cmd:'LCD_DISPLAY',lcdSessionId:lcdSession.lcdSessionId,displaySeq:0,state:'CLEAR'})+'\n')) {
  while (!uart.writeByte(b)) run(100);
  run(1600);
}
injectStopAt = cpu.cycles + 32000;
const faultDeadline = cpu.cycles + 24000000;
while (!replies.slice(faultOffset).some(r => r.cmdId === faultId && r.status === 'ERR')) {
  if (cpu.cycles > faultDeadline) throw Error('Unbounded I2C initialization');
  run(1000);
}
run(1600000);
if (cutOutputsAt === null || cutOutputsAt-injectedStopAt >= 16000) throw Error('Motor-cut IRQ delayed');
const stopState = send({cmdId:'irq-state',cmd:'SOFTWARE_STOP_STATE?'});
if (!stopState.stopPressed || !stopState.stopLocked || stopState.activeCmdId !== null ||
    stopState.clampActiveCmdId !== null || stopState.mainPulseOutput || stopState.auxPulseOutput || stopState.pusherOutput)
  throw Error('Unconfirmed post-IRQ stop');
portC.setPin(2,false); run(1600000);
send({cmdId:'stale-unlock',cmd:'SOFTWARE_STOP_RESET',stopToken:boot.stopToken},'ERR');
send({cmdId:'irq-unlock',cmd:'SOFTWARE_STOP_RESET',stopToken:stopState.stopToken});
run(160000);
const report = { elf, flashBytes: image.length, staticRam: heapEnd - 256, minSP,
  minStackHeapGap: minSP - heapEnd + 1, maxStateOrReplyBytesIncludingLF: maxLine,
  irqMotorCutUs: (cutOutputsAt-injectedStopAt)/16, uartReplies: replies.length, initialPulses, firstPulseUs: pulses.map(p => p.slice(0, 4)),
  phaseStackHeapGap: Object.fromEntries(Object.entries(phaseSP).map(([k, v]) => [k, v - heapEnd + 1])),
  totalInstructions, elapsedSimMs: cpu.cycles / 16000 };
let canary = heapEnd; while (canary < canaryTop && cpu.data[canary] === 0xa5) canary++;
report.untouchedCanaryBytes = canary - heapEnd;
report.minimumFreeRamBytes = Math.min(report.minStackHeapGap, report.untouchedCanaryBytes);
fs.writeFileSync(elf.replace(/\.elf$/i, '-runtime.json'), JSON.stringify(report, null, 2));
{
  if (report.minimumFreeRamBytes < 256) throw Error('Insufficient measured SRAM margin');
  if (report.initialPulses.some(n => n !== 0)) throw Error('Automatic startup servo pulse');
  const expected = [2296, 2193];
  if (report.firstPulseUs.some((values,i) => values.length < 4 ||
      values.some(value => Math.abs(value - expected[i]) > 20)))
    throw Error('First OPEN exceeded the target/jitter envelope (20 us model limit)');
  if (report.maxStateOrReplyBytesIncludingLF > 1024 || report.uartReplies < 70)
    throw Error('Missing or overlong UART reply');
}
console.log(JSON.stringify(report));
