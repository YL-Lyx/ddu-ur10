// A DualSense that is not there, for testing the macOS controller code (MacHid.cs) on a Mac without one.
// macOS lets only Apple-approved programs create a virtual controller, so this library stands between the test and IOKit:
// it adds one device to the list and sends its reports through the callback the test registered. The calls are compiled
// against Apple's headers, so their parameters are checked too. Every other device goes to the real IOKit.
//   clang -dynamiclib -arch arm64 -arch x86_64 -o fakepad.dylib fakepad.c -framework CoreFoundation -framework IOKit
//   DYLD_INSERT_LIBRARIES=fakepad.dylib DDU_UR10_TEST_PAD=1 dotnet DDU.UR10.Core.Tests.dll PadReaderTests
// 250 USB reports per second, fewer on a busy Mac. After FAKEPAD_UNPLUG_AFTER reports in one connection it is unplugged,
// and is back one second later.
#include <CoreFoundation/CoreFoundation.h>
#include <IOKit/IOKitLib.h>
#include <IOKit/hid/IOHIDLib.h>
#include <stdlib.h>
#include <string.h>

#define PAD ((io_service_t)0x7FFFFF01)
#define REPLACE(mine, original) \
  __attribute__((used, section("__DATA,__interpose"))) static const struct { const void *a, *b; } swap_##original = {(const void *)mine, (const void *)original}

static CFTypeRef device;                 // any object will do: only this file looks at it
static CFRunLoopTimerRef timer;
static IOHIDReportCallback onReport;
static IOHIDCallback onRemoved;
static void *reportContext, *removalContext;
static uint8_t *buffer;
static CFIndex bufferSize;
static io_iterator_t fresh;              // the list that has not shown the pad yet
static CFAbsoluteTime backAt;
static int unpluggedOnce;
static uint32_t count, sent, unplugAfter;

static int isPad(IOHIDDeviceRef d) { return device && (CFTypeRef)d == device; }

static kern_return_t list(mach_port_t port, CFDictionaryRef matching, io_iterator_t *iterator) {
  kern_return_t e = IOServiceGetMatchingServices(port, matching, iterator);
  if (!e && CFAbsoluteTimeGetCurrent() >= backAt) fresh = *iterator;
  return e;
}
static io_object_t next(io_iterator_t iterator) {
  if (iterator && iterator == fresh) { fresh = 0; return PAD; }
  return IOIteratorNext(iterator);
}
static kern_return_t release(io_object_t o) { return o == PAD ? 0 : IOObjectRelease(o); }

static CFTypeRef number(int v) { return CFNumberCreate(NULL, kCFNumberIntType, &v); }
static CFTypeRef property(io_registry_entry_t entry, CFStringRef key, CFAllocatorRef a, IOOptionBits options) {
  if (entry != PAD) return IORegistryEntryCreateCFProperty(entry, key, a, options);
  if (CFEqual(key, CFSTR("VendorID"))) return number(0x054C);
  if (CFEqual(key, CFSTR("ProductID"))) return number(0x0CE6);
  if (CFEqual(key, CFSTR("PrimaryUsagePage"))) return number(1);
  if (CFEqual(key, CFSTR("PrimaryUsage"))) return number(5);
  if (CFEqual(key, CFSTR("MaxInputReportSize"))) return number(64);
  if (CFEqual(key, CFSTR("LocationID"))) return number(0x01100000);
  if (CFEqual(key, CFSTR("Transport"))) return CFRetain(CFSTR("USB"));
  if (CFEqual(key, CFSTR("Product"))) return CFRetain(CFSTR("DualSense Wireless Controller"));
  return NULL;
}

static IOHIDDeviceRef create(CFAllocatorRef a, io_service_t service) {
  if (service != PAD) return IOHIDDeviceCreate(a, service);
  device = CFStringCreateMutable(NULL, 0);
  return (IOHIDDeviceRef)device;
}
static IOReturn openDevice(IOHIDDeviceRef d, IOOptionBits o) { return isPad(d) ? (o ? kIOReturnBadArgument : kIOReturnSuccess) : IOHIDDeviceOpen(d, o); }
static IOReturn closeDevice(IOHIDDeviceRef d, IOOptionBits o) {
  if (!isPad(d)) return IOHIDDeviceClose(d, o);
  device = NULL;
  return kIOReturnSuccess;
}
static void registerReport(IOHIDDeviceRef d, uint8_t *report, CFIndex length, IOHIDReportCallback callback, void *context) {
  if (!isPad(d)) { IOHIDDeviceRegisterInputReportCallback(d, report, length, callback, context); return; }
  buffer = report; bufferSize = length; onReport = callback; reportContext = context;
}
static void registerRemoval(IOHIDDeviceRef d, IOHIDCallback callback, void *context) {
  if (!isPad(d)) { IOHIDDeviceRegisterRemovalCallback(d, callback, context); return; }
  onRemoved = callback; removalContext = context;
}

static void tick(CFRunLoopTimerRef t, void *info) {
  if (unplugAfter && sent >= unplugAfter && !unpluggedOnce) {
    unpluggedOnce = 1; backAt = CFAbsoluteTimeGetCurrent() + 1;
    CFRunLoopTimerInvalidate(t);
    if (onRemoved) onRemoved(removalContext, kIOReturnSuccess, (void *)device);
    return;
  }
  if (!onReport || bufferSize < 64) return;
  sent++;
  memset(buffer, 0, 64);
  uint32_t time = ++count * 12000;       // the pad's own clock, a third of a microsecond per step: 4 ms
  buffer[0] = 1;                         // report ID; USB layout
  buffer[1] = 200; buffer[2] = 128; buffer[3] = 128; buffer[4] = 64;
  buffer[7] = (uint8_t)count;
  buffer[8] = 0x28;                      // direction pad released, cross pressed
  memcpy(buffer + 28, &time, 4);
  buffer[53] = 0x08;                     // battery
  onReport(reportContext, kIOReturnSuccess, (void *)device, kIOHIDReportTypeInput, 1, buffer, 64);
}
static void schedule(IOHIDDeviceRef d, CFRunLoopRef loop, CFStringRef mode) {
  if (!isPad(d)) { IOHIDDeviceScheduleWithRunLoop(d, loop, mode); return; }
  const char *after = getenv("FAKEPAD_UNPLUG_AFTER");
  unplugAfter = after ? (uint32_t)atoi(after) : 0;
  sent = 0;
  timer = CFRunLoopTimerCreate(NULL, CFAbsoluteTimeGetCurrent(), 0.004, 0, 0, tick, NULL);
  CFRunLoopAddTimer(loop, timer, mode);
}
static void unschedule(IOHIDDeviceRef d, CFRunLoopRef loop, CFStringRef mode) {
  if (!isPad(d)) { IOHIDDeviceUnscheduleFromRunLoop(d, loop, mode); return; }
  CFRunLoopTimerInvalidate(timer);
  CFRelease(timer);
  timer = NULL;
}

REPLACE(list, IOServiceGetMatchingServices);
REPLACE(next, IOIteratorNext);
REPLACE(release, IOObjectRelease);
REPLACE(property, IORegistryEntryCreateCFProperty);
REPLACE(create, IOHIDDeviceCreate);
REPLACE(openDevice, IOHIDDeviceOpen);
REPLACE(closeDevice, IOHIDDeviceClose);
REPLACE(registerReport, IOHIDDeviceRegisterInputReportCallback);
REPLACE(registerRemoval, IOHIDDeviceRegisterRemovalCallback);
REPLACE(schedule, IOHIDDeviceScheduleWithRunLoop);
REPLACE(unschedule, IOHIDDeviceUnscheduleFromRunLoop);
