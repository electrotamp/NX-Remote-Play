#pragma once
#include <cstdint>
#include <string>
#include <vector>

// The messages the rendezvous server announces to the Switch app ("ANNOUNCE switch" over TCP, once a minute), shown in
// the scrolling banner of the home screen footer. Same request and reply as the desktop and Android apps; see
// COMPATIBILITY.md "Announcements".
namespace Network::Announcements
{
// Render thread, every frame: starts the next request when one is due. Never blocks.
void Poll();

// The banner's text: the announcements joined by a separator, or empty for none.
std::string Text();

// "OK" -> none; "OK a\tb" -> "a • b" (each text's colour ends before the separator); anything else (ERR BADCMD from
// an older server) -> none.
std::string Parse(const std::string &reply);

// One run of banner text and its colour: 0xRRGGBB, or -1 for the normal colour.
struct Segment
{
    std::string text;
    int32_t rgb;
};

// Colour marks: {red} {green} {yellow} {orange} {blue} {white} or {#RRGGBB} start a colour, {/} returns to the normal
// one; other text in braces is shown as written. Same marks and colours in every app (COMPATIBILITY.md K15).
std::vector<Segment> Segments(const std::string &text);

// Before exit: stops a request in flight.
void Join();
} // namespace Network::Announcements
