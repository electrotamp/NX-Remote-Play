// Request and verify engine clock rates through clkrst and mm:u.
#pragma once
#include <stratosphere.hpp>

namespace ams::mitm::applet
{


/* pcv module ids, as clkrst takes them (libnx pcv.h) */
constexpr u32 PcvModule_VIC = 0x4000002F;
constexpr u32 PcvModule_NVENC = 0x40000030;
constexpr u32 PcvModule_NVJPG = 0x40000031;
constexpr u32 PcvModule_NVDEC = 0x40000032;

/* The clock clkrst reports for one module. False if it could not be read. */
bool ClockRateOf(u32 pcv_module, u32 *out_hz);

constexpr u32 PcvModule_Cpu = 0x40000001;

/* The CPU reads each game frame, and a 1920x1080 frame takes 14-16 ms at 1020 MHz, so 60 fps streams fall to
 * 35-42 fps. While a stream runs the CPU is held at StreamCpuHz (the clock switch-frame-tap asks for at 1080p60): Hold raises it
 * and remembers the rate before, again whenever another component lowered it; Release puts the remembered rate back. */
constexpr u32 StreamCpuHz = 1785000000;
void CpuClockHold(const char *who);
void CpuClockRelease(const char *who);

/* One log line per engine: the clock clkrst reports right now. */

/* Engine requests can exist while clocks are idle; use ClockEnsure before submitting work. */
bool ClocksHoldForEngines(const char *who);

/* make sure `pcv_module` is clocked RIGHT NOW. Re-applies the mm:u
 * request for that engine and reads the clock back through clkrst,
 * escalating until it is non-zero or the budget is spent:
 *   1. SetAndWait(max) on the existing request
 *   2. SetAndWait(0) then SetAndWait(max) - defeats a cached "no change"
 *   3. Finalize, fresh InitializeWithId, SetAndWait(max)
 * Which step brings it back is itself evidence of how the clock was lost.
 * Returns the rate clkrst reports, 0 if it never came up. */
u32 ClockEnsure(u32 pcv_module, const char *who);

/* NVENC falls from 979.2 to 460.8 MHz partway through some boots and stays there although our mm:u request still asks for
 * the maximum. Call with the rate clkrst just reported. When it is below the best rate seen this boot: logs every engine
 * clock and what mm:u holds for our requests (once per new rate), then sets the best rate directly through clkrst
 * SetClockRate, as sys-clk does for the CPU, and logs the result when it changes. Returns the rate after. */
u32 NvencClockWatch(u32 hz, const char *who);

/* Partway through some boots NVENC falls to 268.8 MHz and the VIC, which shares its clock domain, to 192 MHz;
 * NvencClockWatch put only NVENC back, and only every ~40 s, so the VIC stayed slow (1080p conversion 7-11 ms instead of
 * ~1-2) for the rest of the boot. Called once a second while streaming: when either engine is below its best rate
 * (VIC: the highest rate clkrst lists), re-applies our mm:u requests at maximum and then sets both rates through clkrst.
 * Logs the first repairs of a boot. ClockVicHz/ClockNvencHz return the last rates it read, for the window log line. */
void VideoClockHold(const char *who);
u32 ClockVicHz();
u32 ClockNvencHz();

/* Ends the clock watch the survey thread runs while it holds clocks. */

/* Starts the survey thread when "clk" is armed: at t=wait it surveys,
 * holds, surveys again, and (if no engine probe is armed) releases. */

} // namespace ams::mitm::applet
