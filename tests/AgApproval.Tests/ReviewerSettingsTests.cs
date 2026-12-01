using AgApproval;
using System.Text.Json.Nodes;

public static class ReviewerSettingsTests
{
    public static async Task RunAsync(Func<string,Func<Task>,Task> test)
    {
        static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
        await test("reviewer presets, safe IDs and normalized effort",()=>{
            var s=new Settings();
            Check(s.Selection==new ReviewerSelection("codex-auto-review","low"),"wrong defaults");
            foreach(var model in new[]{"gpt-6-luna","codex-auto-review","custom/reviewer:v1","A_B.2"})
                foreach(var effort in Settings.Efforts)
                    Check(Settings.NormalizeSelection(new(model,effort.ToUpperInvariant()))==new ReviewerSelection(model,effort),"selection changed");
            foreach(var model in new[]{"","has space","a\n",new string('a',129),"a\"b","模型"})
                Check(!Settings.IsValidModelId(model),"unsafe model accepted");
            foreach(var effort in new[]{"","ultra"," low","none"}) {
                bool rejected=false;try{Settings.NormalizeSelection(new("gpt-6-luna",effort));}catch(InvalidDataException){rejected=true;}
                Check(rejected,"invalid effort accepted");
            }
            return Task.CompletedTask;
        });
        await test("custom model transactions preserve fields and reset removed selection",()=>{
            var doc=JsonNode.Parse("{\"future\":{\"keep\":true}}")!.AsObject();
            AgApproval.Program.UpdateReviewerDocument(doc,"add-model","custom/reviewer:v1",name:"My reviewer");
            AgApproval.Program.UpdateReviewerDocument(doc,"set-model","custom/reviewer:v1","MAX");
            Check(Json.Text(doc,"effort")=="max"&&doc["reviewerSettingsVersion"]!.GetValue<int>()==1,"normalization/version lost");
            foreach(var id in new[]{"gpt-6-luna","codex-auto-review","custom/reviewer:v1"}) {
                var before=doc.ToJsonString(); bool rejected=false;
                try{AgApproval.Program.UpdateReviewerDocument(doc,"add-model",id);}catch(InvalidDataException){rejected=true;}
                Check(rejected&&before==doc.ToJsonString(),"duplicate add changed document");
            }
            AgApproval.Program.UpdateReviewerDocument(doc,"remove-model","custom/reviewer:v1");
            Check(Json.Text(doc,"model")=="codex-auto-review"&&Json.Text(doc,"effort")=="low"&&
                doc["customModels"]!.AsArray().Count==0&&doc["future"]!["keep"]!.GetValue<bool>(),"remove transaction lost fallback or unrelated fields");
            return Task.CompletedTask;
        });
        await test("reviewer snapshot remains immutable during concurrent hot switches",async()=>{
            var s=new Settings();var captured=s.Selection;
            var writer=Task.Run(()=>{for(int i=0;i<20000;i++)s.SetReviewerSelection(i%2==0?new("gpt-6-luna","max"):new("codex-auto-review","low"));});
            while(!writer.IsCompleted) {
                var selection=s.Selection;
                Check(selection==new ReviewerSelection("codex-auto-review","low")||selection==new ReviewerSelection("gpt-6-luna","max"),"torn model/effort pair");
            }
            await writer;Check(captured==new ReviewerSelection("codex-auto-review","low"),"captured snapshot changed");
        });
    }
}
