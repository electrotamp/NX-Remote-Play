#include "Announcements.hpp"
#include "PunchConnector.hpp"
#include "RendezvousClient.hpp"

#include <atomic>
#include <cctype>
#include <cerrno>
#include <chrono>
#include <mutex>
#include <thread>

#include "DnsClient.hpp"
#include <arpa/inet.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <unistd.h>

namespace Network::Announcements
{
namespace
{
constexpr auto Interval = std::chrono::seconds(60);
constexpr int TimeoutMs = 3000;
constexpr size_t MaxReply = 1 << 20; // a sanity bound only; announcements have no length limit

std::mutex g_mutex;
std::string g_text;
std::thread g_thread;
std::atomic<bool> g_running{false}, g_stop{false};
int g_failures = 0; // worker thread only, one request at a time
std::chrono::steady_clock::time_point g_next;

// Waits up to TimeoutMs for the socket to become readable (read) or writable (connect finished).
bool Wait(int s, bool read)
{
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(TimeoutMs);
    while (!g_stop && std::chrono::steady_clock::now() < deadline)
    {
        fd_set set;
        FD_ZERO(&set);
        FD_SET(s, &set);
        timeval tv{0, 200 * 1000};
        int ready = select(s + 1, read ? &set : nullptr, read ? nullptr : &set, nullptr, &tv);
        if (ready > 0)
            return true;
        if (ready < 0)
            return false;
    }
    return false;
}

// One request; false when the server could not be asked.
bool Ask(const std::string &host, uint16_t port, std::string &reply)
{
    uint32_t ip = 0;
    if (!Dns::ResolveBlocking(host, ip, TimeoutMs))
        return false;
    int s = socket(AF_INET, SOCK_STREAM, 0);
    if (s < 0)
        return false;
    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    addr.sin_addr.s_addr = ip;
    fcntl(s, F_SETFL, fcntl(s, F_GETFL, 0) | O_NONBLOCK);
    bool ok = false;
    int rc = connect(s, (const sockaddr *)&addr, sizeof(addr));
    if ((rc == 0 || errno == EINPROGRESS || errno == EAGAIN) && Wait(s, false))
    {
        int err = 0;
        socklen_t len = sizeof(err);
        getsockopt(s, SOL_SOCKET, SO_ERROR, &err, &len);
        const std::string request = "ANNOUNCE switch" NXRP_RENDEZVOUS_TAG "\n";
        if (err == 0 && send(s, request.data(), request.size(), 0) == (ssize_t)request.size())
        {
            char buffer[512];
            while (reply.size() < MaxReply && Wait(s, true))
            {
                ssize_t n = recv(s, buffer, sizeof(buffer), 0);
                if (n <= 0)
                    break;
                reply.append(buffer, (size_t)n);
                size_t end = reply.find('\n');
                if (end != std::string::npos)
                {
                    reply.resize(end);
                    if (!reply.empty() && reply.back() == '\r')
                        reply.pop_back();
                    ok = true;
                    break;
                }
            }
        }
    }
    close(s);
    return ok;
}

void Run(std::string host, uint16_t port)
{
    std::string reply;
    if (Ask(host, port, reply))
    {
        g_failures = 0;
        std::lock_guard<std::mutex> lock(g_mutex);
        g_text = Parse(reply);
    }
    else if (++g_failures >= 2) // one lost request does not make the banner blink
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        g_text.clear();
    }
    g_running = false;
}
} // namespace

std::string Parse(const std::string &reply)
{
    if (reply.compare(0, 3, "OK ") != 0)
        return {};
    std::string text;
    size_t start = 3;
    while (start <= reply.size())
    {
        size_t tab = reply.find('\t', start);
        std::string part = reply.substr(start, tab == std::string::npos ? std::string::npos : tab - start);
        while (!part.empty() && part.front() == ' ')
            part.erase(0, 1);
        while (!part.empty() && part.back() == ' ')
            part.pop_back();
        if (!part.empty())
            text += (text.empty() ? "" : "{/}   \xE2\x80\xA2   ") + part;
        if (tab == std::string::npos)
            break;
        start = tab + 1;
    }
    return text;
}

namespace
{
bool Colour(std::string name, int32_t &rgb)
{
    for (char &c : name)
        c = (char)std::tolower((unsigned char)c);
    static const struct
    {
        const char *name;
        int32_t rgb;
    } named[] = {{"red", 0xFF5A61},    {"green", 0x40E073}, {"yellow", 0xFFDB4D},
                 {"orange", 0xFF9E38}, {"blue", 0x6BC2FF},  {"white", 0xFFFFFF}};
    for (const auto &n : named)
        if (name == n.name)
        {
            rgb = n.rgb;
            return true;
        }
    if (name == "/")
    {
        rgb = -1;
        return true;
    }
    if (name.size() != 7 || name[0] != '#')
        return false;
    int32_t value = 0;
    for (size_t i = 1; i < 7; i++)
    {
        const char c = name[i];
        const int digit = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
        if (digit < 0)
            return false;
        value = value * 16 + digit;
    }
    rgb = value;
    return true;
}
} // namespace

std::vector<Segment> Segments(const std::string &text)
{
    std::vector<Segment> parts;
    std::string run;
    int32_t rgb = -1;
    for (size_t i = 0; i < text.size();)
    {
        const size_t close = text[i] == '{' ? text.find('}', i) : std::string::npos;
        int32_t next;
        if (close != std::string::npos && Colour(text.substr(i + 1, close - i - 1), next))
        {
            if (!run.empty())
            {
                parts.push_back({run, rgb});
                run.clear();
            }
            rgb = next;
            i = close + 1;
        }
        else
            run += text[i++];
    }
    if (!run.empty())
        parts.push_back({run, rgb});
    return parts;
}

void Poll()
{
    const auto now = std::chrono::steady_clock::now();
    if (g_running || now < g_next)
        return;
    std::string host;
    uint16_t port = 0;
    if (!Network::Rendezvous::GetServerConfig(host, port))
        return;
    if (g_thread.joinable())
        g_thread.join(); // already finished: g_running is false
    g_next = now + Interval;
    g_running = true;
    g_thread = std::thread(Run, host, port);
}

std::string Text()
{
    std::lock_guard<std::mutex> lock(g_mutex);
    return g_text;
}

void Join()
{
    g_stop = true;
    if (g_thread.joinable())
        g_thread.join();
}
} // namespace Network::Announcements
