using System.Globalization;
using System.Text.RegularExpressions;
using Aiursoft.Polls.Entities;
using Aiursoft.Polls.Services;
using Aiursoft.Polls.Services.BackgroundJobs;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Polls.Tests.IntegrationTests;

[TestClass]
public class ExamAttemptIntegrationTests : TestBase
{
    [TestMethod]
    public async Task AttemptSnapshotsScoresAndKeepsHistory()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var service = scope.ServiceProvider.GetRequiredService<ExamAttemptService>();
        var admin = await userManager.FindByEmailAsync("admin@default.com");
        Assert.IsNotNull(admin);

        var poll = new Poll
        {
            Title = "On-call license",
            CreatedById = admin.Id,
            State = PollState.Published,
            AccessType = AccessType.RegisteredOnly,
            Deadline = DateTime.UtcNow.AddDays(1),
            QuestionsPerAttempt = 2,
            ShuffleQuestions = true,
            ShuffleOptions = true,
            DurationMinutes = 30,
            FullScore = 4,
            PartialScore = 2,
            OverSelectionScore = 0,
            PassingScore = 6,
            PassMessage = "Qualified for on-call duty.",
            FailMessage = "Training is required before retrying."
        };
        context.Polls.Add(poll);
        for (var i = 0; i < 3; i++)
        {
            context.Questions.Add(new Question
            {
                Poll = poll,
                PollId = poll.Id,
                Title = $"Question {i}",
                Explanation = $"Explanation {i}",
                Type = QuestionType.MultipleChoice,
                Order = i,
                Options =
                [
                    new Option { Content = "A", IsCorrect = true },
                    new Option { Content = "B", IsCorrect = true },
                    new Option { Content = "C", IsCorrect = false }
                ]
            });
        }
        await context.SaveChangesAsync();

        var first = await service.StartAttemptAsync(poll, admin, "127.0.0.1", null);
        Assert.AreEqual(2, first.AttemptQuestions?.Count);
        Assert.AreEqual(8m, first.MaxScore);
        Assert.AreEqual(1, first.AttemptNumber);
        Assert.IsTrue(first.ExpiresAt > first.StartedAt);

        // Relational timestamp columns do not preserve DateTime.Kind.
        first.ExpiresAt = DateTime.SpecifyKind(first.ExpiresAt.AddMinutes(1), DateTimeKind.Unspecified);
        await context.SaveChangesAsync();

        // Reloading an ongoing exam must preserve its UTC countdown deadline.
        for (var reload = 0; reload < 2; reload++)
        {
            var voteResponse = await Http.GetAsync($"/Polls/Vote/{poll.Id}");
            voteResponse.EnsureSuccessStatusCode();
            var voteHtml = await voteResponse.Content.ReadAsStringAsync();
            foreach (var (name, expected) in new[] { ("expires-at", first.ExpiresAt), ("started-at", first.StartedAt) })
            {
                var timestamp = Regex.Match(voteHtml, $"data-{name}=\"([^\"]+)\"");
                Assert.IsTrue(timestamp.Success, $"Missing {name} in the exam countdown.");
                var value = timestamp.Groups[1].Value;
                Assert.EndsWith("Z", value, "Countdown timestamps must carry an explicit UTC zone.");
                Assert.AreEqual(expected, DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).UtcDateTime);
            }
        }

        var snapshots = first.AttemptQuestions!.OrderBy(q => q.DisplayOrder).ToList();
        var q1Correct = snapshots[0].Options!.Where(o => o.IsCorrect).ToList();
        var q2Correct = snapshots[1].Options!.Where(o => o.IsCorrect).ToList();
        await service.SaveSelectionsAsync(first, snapshots[0].Id, [q1Correct[0].Id]);
        await service.SaveSelectionsAsync(first, snapshots[1].Id, q2Correct.Select(o => o.Id));
        await service.FinalizeAsync(first);

        var completed = await service.GetAttemptAsync(first.Id);
        Assert.IsNotNull(completed);
        Assert.AreEqual(6m, completed.Score);
        Assert.IsTrue(completed.Passed);
        Assert.AreEqual(AttemptStatus.Submitted, completed.Status);

        var sourceQuestion = await context.Questions.FindAsync(snapshots[0].SourceQuestionId);
        sourceQuestion!.Title = "Changed after submission";
        await context.SaveChangesAsync();
        Assert.AreNotEqual(sourceQuestion.Title, snapshots[0].Title, "Attempt history must use its immutable snapshot.");

        var second = await service.StartAttemptAsync(poll, admin, "127.0.0.1", null);
        Assert.AreEqual(2, second.AttemptNumber);
        Assert.AreNotEqual(first.Id, second.Id);
        foreach (var question in second.AttemptQuestions ?? [])
            await service.SaveSelectionsAsync(second, question.Id, question.Options!.Where(o => o.IsCorrect).Select(o => o.Id));
        await service.FinalizeAsync(second);
        Assert.AreEqual(8m, (await service.GetAttemptAsync(second.Id))!.Score);
        Assert.AreEqual(2, await context.Submissions.CountAsync(s => s.PollId == poll.Id && s.UserId == admin.Id));

        var resultResponse = await Http.GetAsync($"/Polls/AttemptResult/{first.Id}");
        var resultHtml = await resultResponse.Content.ReadAsStringAsync();
        Assert.Contains("exam-score-orb", resultHtml);
        Assert.Contains("alert-outline-coloured", resultHtml);
        Assert.Contains("Qualified for on-call duty.", resultHtml);
        Assert.Contains(snapshots[0].Explanation!, resultHtml, "Partial answers must show their explanation.");
        Assert.DoesNotContain(snapshots[1].Explanation!, resultHtml, "Fully correct answers must not reveal their explanation.");

        var historyResponse = await Http.GetAsync($"/Polls/Submissions/{poll.Id}");
        var historyHtml = await historyResponse.Content.ReadAsStringAsync();
        Assert.Contains("Employee performance", historyHtml);
        Assert.Contains("Detailed attempt log", historyHtml);
        Assert.Contains("6 &#x2192; 8", historyHtml);

        var expired = await service.StartAttemptAsync(poll, admin, "127.0.0.1", null);
        expired.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await context.SaveChangesAsync();
        var finalizer = scope.ServiceProvider.GetRequiredService<ExpiredExamAttemptJob>();
        await finalizer.ExecuteAsync();
        Assert.AreEqual(AttemptStatus.Expired, (await service.GetAttemptAsync(expired.Id))!.Status);
    }

    [TestMethod]
    public async Task ResultsExportCsvSubmissionDetailAndDashboardReflectFinalizedAttemptSelections()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var service = scope.ServiceProvider.GetRequiredService<ExamAttemptService>();
        var admin = await userManager.FindByEmailAsync("admin@default.com");
        Assert.IsNotNull(admin);

        var poll = new Poll
        {
            Title = "Attempt Results Aggregation Exam",
            CreatedById = admin.Id,
            State = PollState.Published,
            AccessType = AccessType.RegisteredOnly,
            Visibility = ResultVisibility.CreatorOnly,
            Deadline = DateTime.UtcNow.AddDays(1),
            QuestionsPerAttempt = 1,
            ShuffleQuestions = false,
            ShuffleOptions = false,
            DurationMinutes = 30
        };
        context.Polls.Add(poll);
        context.Questions.Add(new Question
        {
            Poll = poll,
            PollId = poll.Id,
            Title = "Preferred Language",
            Type = QuestionType.SingleChoice,
            Order = 1,
            Options =
            [
                new Option { Content = "CSharpChoice", IsCorrect = true, DisplayOrder = 1 },
                new Option { Content = "RustChoice", IsCorrect = false, DisplayOrder = 2 }
            ]
        });
        await context.SaveChangesAsync();

        var attempt = await service.StartAttemptAsync(poll, admin, "127.0.0.1", null);
        var attemptQuestion = attempt.AttemptQuestions!.Single();
        var csharpOption = attemptQuestion.Options!.Single(o => o.Content == "CSharpChoice");
        await service.SaveSelectionsAsync(attempt, attemptQuestion.Id, [csharpOption.Id]);
        await service.FinalizeAsync(attempt);

        // 1. Results page must aggregate AttemptSelections (100% on CSharpChoice, 0% on RustChoice)
        var resultsResponse = await Http.GetAsync($"/Polls/Results/{poll.Id}");
        resultsResponse.EnsureSuccessStatusCode();
        var resultsHtml = await resultsResponse.Content.ReadAsStringAsync();
        Assert.Contains("CSharpChoice", resultsHtml);
        Assert.Contains("100%", resultsHtml);

        // 2. ExportCsv must populate the selected option content rather than blank columns
        var csvResponse = await Http.GetAsync($"/Polls/ExportCsv/{poll.Id}");
        csvResponse.EnsureSuccessStatusCode();
        var csv = await csvResponse.Content.ReadAsStringAsync();
        Assert.Contains("Preferred Language", csv);
        Assert.Contains("\"CSharpChoice\"", csv);

        // 3. SubmissionDetail must mark the chosen attempt option as Selected
        var detailResponse = await Http.GetAsync($"/Polls/SubmissionDetail/{attempt.Id}");
        detailResponse.EnsureSuccessStatusCode();
        var detailHtml = await detailResponse.Content.ReadAsStringAsync();
        Assert.Contains("CSharpChoice", detailHtml);
        Assert.Contains("Selected", detailHtml);

        // 4. Dashboard My Voting History must link directly to AttemptResult/{attempt.Id}
        var dashboardResponse = await Http.GetAsync("/Dashboard");
        dashboardResponse.EnsureSuccessStatusCode();
        var dashboardHtml = await dashboardResponse.Content.ReadAsStringAsync();
        Assert.Contains($"/Polls/AttemptResult/{attempt.Id}", dashboardHtml);
    }
}
