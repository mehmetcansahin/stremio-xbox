#include "libtorrent/aux_/consumer_recovery.hpp"
#include "libtorrent/aux_/active_consumer_queue.hpp"
#include "ReadWaitTracker.hpp"
#include <iostream>
#include <stdexcept>
void require(bool v, char const* message) { if (!v) throw std::runtime_error(message); }

void test_active_consumer_queue()
{
    using namespace libtorrent;
    using namespace libtorrent::aux;
    auto const start = time_point{} + seconds(100);
    auto const deadline = start - seconds(10);
    consumer_recovery recovery;
    active_consumer_queue_pass pass;
    int const initial_budget = pass.orphan_budget;
    require(initial_budget > 0 && initial_budget <= 4, "orphan recovery must remain bounded");
    active_consumer_counts orphan{16, 12, 0, 3}, busy{16, 12, 0, 4};
    require(pass.choose(recovery, deadline, start + seconds(3), orphan) == active_consumer_choice::none,
        "unregistered forecast gained queue exception");
    recovery.set(true, start);
    require(pass.choose(recovery, deadline, start + milliseconds(999), orphan) == active_consumer_choice::none,
        "orphan bypassed activation grace");
    require(pass.choose(recovery, start + seconds(2), start + seconds(2), orphan) == active_consumer_choice::none,
        "equal deadline is not overdue");
    require(pass.choose(recovery, start + seconds(3), start + seconds(2), orphan) == active_consumer_choice::none,
        "future deadline gained queue exception");
    require(pass.choose(recovery, deadline, start + seconds(1), orphan) == active_consumer_choice::orphan,
        "partially owned piece lost bounded orphan rescue");
    require(pass.choose(recovery, deadline, start + seconds(3), {16, 12, 4, 0}) == active_consumer_choice::none,
        "writing-only piece gained recovery");
    require(pass.choose(recovery, deadline, start + seconds(3), {16, 12, 0, 5}) == active_consumer_choice::none,
        "invalid picker counts gained recovery");
    pass.admitted(active_consumer_choice::orphan, false);
    require(pass.orphan_budget == initial_budget, "failed peer admission consumed shared orphan budget");
    pass.admitted(active_consumer_choice::busy, true);
    require(pass.orphan_budget == initial_budget, "busy admission consumed orphan budget");
    active_consumer_counts available{16, 8, 0, 3};
    for (int admitted = 0; admitted < initial_budget; ++admitted)
    {
        require(pass.choose(recovery, deadline, start + seconds(3), available) == active_consumer_choice::orphan,
            "shared budget exhausted before its successful admissions");
        pass.admitted(active_consumer_choice::orphan, true);
        ++available.requested;
    }
    require(pass.orphan_budget == 0, "successful orphan admissions did not consume shared budget");
    require(pass.choose(recovery, deadline, start + seconds(3), available) == active_consumer_choice::none,
        "another peer bypassed the exhausted shared orphan budget");
    require(pass.choose(recovery, deadline, start + seconds(3), busy) == active_consumer_choice::busy,
        "filled final orphan did not permit bounded busy recovery");
    require(active_consumer_queue_pass::allowance(recovery, deadline, start + milliseconds(1999), busy) == 1,
        "third restricted owner allowed before two seconds");
    require(active_consumer_queue_pass::allowance(recovery, deadline, start + milliseconds(2000), busy) == 2,
        "third restricted owner allowance absent");
    require(recovery.allowance(40, deadline, start + seconds(3)) == 40
        && active_consumer_queue_pass::allowance(recovery, deadline, start + seconds(3), busy) == 2,
        "learned allowance leaked into restricted queue admission");
    active_consumer_queue_pass next_pass;
    require(next_pass.choose(recovery, deadline, start + seconds(3), orphan) == active_consumer_choice::orphan,
        "next scheduling pass lost bounded orphan budget");
    consumer_recovery forecast;
    require(!active_consumer_queue_pass::visit(true, forecast, deadline, start + seconds(3), busy)
        && active_consumer_queue_pass::visit(true, recovery, deadline, start + seconds(3), busy),
        "recovery-only continuation did not separate forecast from later active entry");
    require(active_consumer_queue_pass::visit(false, forecast, deadline, start + seconds(3), {16, 0, 0, 0}),
        "ordinary entry visitation changed");
    recovery.set(false, start + seconds(4));
    require(pass.choose(recovery, deadline, start + seconds(5), busy) == active_consumer_choice::none,
        "disabled lease retained queue exception");
}
void test_active_consumer_bootstrap()
{
    using namespace libtorrent;
    using namespace libtorrent::aux;
    auto const start = time_point{} + seconds(100);
    auto const deadline = start - seconds(10);
    active_consumer_counts counts{1024, 0, 0, 0};
    consumer_recovery recovery;
    active_consumer_queue_pass pass;
    require(!active_consumer_queue_pass::visit(true, recovery, deadline, start + seconds(3), counts)
        && pass.choose(recovery, deadline, start + seconds(3), counts) == active_consumer_choice::none,
        "cold forecast gained first-request bootstrap");
    recovery.set(true, start);
    require(pass.choose(recovery, deadline, start + milliseconds(999), counts) == active_consumer_choice::none,
        "first-request bootstrap bypassed activation grace");
    require(pass.choose(recovery, start + seconds(1), start + seconds(1), counts) == active_consumer_choice::none
        && pass.choose(recovery, start + seconds(2), start + seconds(1), counts) == active_consumer_choice::none,
        "first-request bootstrap bypassed an unexpired deadline");
    require(active_consumer_queue_pass::visit(true, recovery, deadline, start + seconds(1), counts),
        "queue cutoff skipped an overdue active piece with no requested blocks");
    int const budget = pass.orphan_budget;
    pass.admitted(active_consumer_choice::orphan, false);
    require(pass.orphan_budget == budget, "failed bootstrap spent the shared budget");
    for (int admitted = 0; admitted < budget; ++admitted)
    {
        require(pass.choose(recovery, deadline, start + seconds(1), counts) == active_consumer_choice::orphan,
            "active cold piece could not start an unowned block");
        pass.admitted(active_consumer_choice::orphan, true);
        ++counts.requested;
    }
    require(pass.choose(recovery, deadline, start + seconds(1), counts) == active_consumer_choice::none,
        "another peer bypassed the shared bootstrap/orphan budget");
    active_consumer_queue_pass next_pass;
    require(next_pass.choose(recovery, deadline, start + seconds(1), {1024, 0, 0, 0}) == active_consumer_choice::orphan,
        "a later active piece visit lost its bounded first request");
    require(next_pass.choose(recovery, deadline, start + seconds(3), {1024, 1023, 1, 0}) == active_consumer_choice::none
        && next_pass.choose(recovery, deadline, start + seconds(3), {1024, 1024, 0, 0}) == active_consumer_choice::none,
        "bootstrap manufactured busy recovery without an outstanding request");
    recovery.set(false, start + seconds(4));
    require(next_pass.choose(recovery, deadline, start + seconds(5), {1024, 0, 0, 0}) == active_consumer_choice::none,
        "revoked decoder lease retained first-request bootstrap");
}

int main()
{
    try {
        using namespace libtorrent;
        auto const now = time_point{} + seconds(100);
        aux::consumer_recovery recovery;
        require(recovery.allowance(0, now - seconds(60), now + seconds(60)) == 0, "forecast gained recovery");
        recovery.set(true, now);
        require(recovery.allowance(0, now - seconds(60), now + milliseconds(999)) == 0, "old deadline bypassed activation grace");
        recovery.set(true, now + milliseconds(400));
        require(recovery.allowance(0, now, now + milliseconds(1000)) == 1, "retry reset activation");
        require(recovery.allowance(0, now, now + milliseconds(1999)) == 1, "third owner enabled early");
        require(recovery.allowance(0, now, now + milliseconds(2000)) == 2, "third owner not enabled");
        require(recovery.allowance(0, now, now + seconds(1000)) == 2, "fallback exceeded two extra owners");
        require(recovery.allowance(4, now, now + seconds(1000)) == 4, "native estimator was capped");
        require(recovery.allowance(0, now + seconds(20), now + seconds(10)) == 0, "future deadline recovered early");
        recovery.set(false, now + seconds(11));
        require(recovery.allowance(0, now, now + seconds(20)) == 0, "disabled recovery survived");
        recovery.set(true, now + seconds(20));
        require(recovery.allowance(0, now, now + seconds(20) + milliseconds(999)) == 0, "new activation inherited prior clock");
        nt::ReadWaitTracker waits;
        waits.begin(1, 7, 100, true); waits.waiting(1, 3);
        require(waits.recovery_piece(1, 7) == 3 && waits.recovery_piece(1, 8) == -1, "selected-file guard failed");
        waits.begin(1, 7, 100, true); waits.waiting(1, 3);
        require(waits.recovery_piece(1, 7) == 3, "logical retry lost eligible wait");
        waits.clear_recovery(7); waits.begin(1, 7, 100, true); waits.waiting(1, 3);
        require(waits.recovery_piece(1, 7) == -1, "late retry escaped zero-hint fence");
        waits.end(1); waits.begin(2, 7, 200, true); waits.waiting(2, 4);
        require(waits.recovery_piece(2, 7) == 4, "fresh logical read inherited tombstone");
        waits.invalidate(7); waits.waiting(2, 5);
        require(waits.recovery_piece(2, 7) == -1, "late old read escaped reset fence");
        waits.end(2); waits.waiting(2, 5);
        require(waits.recovery_piece(2, 7) == -1, "ended logical read re-enabled");
        waits.begin(2, 7, 200); waits.waiting(2, 4);
        require(waits.recovery_piece(2, 7) == -1, "implicit late poll recreated ended eligibility");
        waits.begin(2, 7, 200, true);
        require(waits.recovery_piece(2, 7) == -1, "re-registering existing late poll revived ended ID");
        waits.begin(3, 7, 300, true); waits.waiting(3, 4);
        require(waits.recovery_piece(3, 7) == 4, "fresh explicit registration denied");
        waits.begin(0, 7, 300, true); waits.waiting(0, 4);
        require(waits.recovery_piece(0, 7) == -1, "legacy anonymous poll gained recovery");
        test_active_consumer_bootstrap();
        test_active_consumer_queue();
        std::cout << "Active consumer queue admission controls passed\n";
        std::cout << "Consumer recovery policy and eligibility tests passed\n";
        return 0;
    } catch (std::exception const& error) { std::cerr << error.what() << '\n'; return 1; }
}
