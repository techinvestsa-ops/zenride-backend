using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Driver.Queries;
using Izigo.Application.Features.Quotes.Commands;
using Izigo.Application.Features.Quotes.Dtos;
using Izigo.Application.Features.Rides.Commands;
using Izigo.Application.Features.Rides.Dtos;
using Izigo.Application.Features.Rides.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Sharing;

public class BookForSomeoneTests
{
    private static async Task<RideDetailDto> Book(SharingWorld w, ForSomeoneElseDto? passenger)
    {
        var quote = await new CreateQuoteHandler(w.Db, FakeServices.Geo(), FakeServices.QuoteSettings())
            .Handle(new CreateQuoteCommand(w.Rider.Id, new CreateQuoteRequest("ride",
                new QuoteLocationInput("Kaloum", 9.51, -13.71, null),
                new QuoteLocationInput("Ratoma", 9.64, -13.58, null), null, null, null, null)), default);
        return await new CreateRideHandler(w.Db, new Mock<IIdempotencyService>().Object, FakeServices.AppSettings(),
                FakeServices.QuoteSettings(), new Mock<IJobDispatcher>().Object, FakeServices.Realtime())
            .Handle(new CreateRideCommand(w.Rider.Id, new CreateRideRequest(quote.QuoteId, quote.Options[0].ClassCode,
                "cash", null, null, null, passenger), null), default);
    }

    [Fact]
    public async Task A_ride_for_a_parent_runs_beside_your_own_and_the_driver_sees_their_name()
    {
        using var w = new SharingWorld();   // already riding
        var ride = await Book(w, new ForSomeoneElseDto(" Kadiatou Diallo ", "+224623333333"));
        ride.ForSomeoneElse!.Name.Should().Be("Kadiatou Diallo");
        w.Db.TripShares.Should().ContainSingle(s => s.Kind == "passenger" && s.SubjectId == ride.TripId);

        var active = await new GetActiveRideHandler(w.Db, FakeServices.AppSettings(), FakeServices.QuoteSettings()).Handle(new(w.Rider.Id), default);
        active!.TripId.Should().Be(w.Trip.Id, "your own ride comes first");
        (await new GetRidesForOthersHandler(w.Db, FakeServices.AppSettings(), FakeServices.QuoteSettings()).Handle(new(w.Rider.Id), default))
            .Should().ContainSingle(r => r.TripId == ride.TripId);

        var trip = w.Db.Trips.Single(t => t.Id == ride.TripId);
        trip.DriverId = w.Driver.Id;
        trip.JobState = JobState.Accepted;
        await w.Db.SaveChangesAsync();
        var job = await new GetJobHandler(w.Db).Handle(new GetJobQuery(w.Driver.Id, ride.TripId), default);
        job.Customer.Name.Should().Be("Kadiatou");
        System.Text.Json.JsonSerializer.Serialize(job).Should().NotContain("623333333");
    }

    [Fact]
    public async Task A_bad_number_is_refused_and_there_is_a_limit()
    {
        using var w = new SharingWorld();
        await w.Invoking(x => Book(x, new ForSomeoneElseDto("Kadiatou", "623"))).Should().ThrowAsync<ArgumentException>();
        await w.Invoking(x => Book(x, new ForSomeoneElseDto("", "+224623333333"))).Should().ThrowAsync<ArgumentException>();
        await Book(w, new ForSomeoneElseDto("Kadiatou", "+224623333333"));
        await Book(w, new ForSomeoneElseDto("Papa", "+224624444444"));
        await w.Invoking(x => Book(x, new ForSomeoneElseDto("Oncle", "+224625555555"))).Should().ThrowAsync<InvalidOperationException>();
    }
}
