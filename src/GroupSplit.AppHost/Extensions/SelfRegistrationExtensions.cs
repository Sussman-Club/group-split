#pragma warning disable ASPIREPIPELINES001

using Aspire.Hosting.Pipelines;

namespace GroupSplit.AppHost.Extensions;

public static class SelfRegistrationExtensions
{
    // The Compose variable realms.json interpolates is this name in screaming-snake form, as
    // for the Google and mail switches.
    private const string EnabledParameterName = "self-registration-enabled";

    private const string RealmVariable = "SELF_REGISTRATION_ENABLED";

    extension(IResourceBuilder<KeycloakResource> keycloak)
    {
        /// <summary>
        /// Whether people can create their own accounts on the sign-in page (#358). Off unless
        /// a deployment turns it on.
        /// <para>
        /// One switch for three realm settings, because none of them is safe without the
        /// others: <c>registrationAllowed</c>; <c>verifyEmail</c>, since an account nobody
        /// verified can be opened for anyone's address; and the flow Google's first sign-in
        /// runs, which links on the address alone only while sign-up is off and asks for the
        /// account's password once it is on. Keycloak reads it on a first-boot import and the
        /// realm worker on every start after.
        /// </para>
        /// <para>
        /// Turning it on needs mail, for the verification and for the password reset that
        /// somebody locked out of a squatted address uses. That, and the value being exactly
        /// <c>true</c> or <c>false</c> (it is part of a flow's name), are checked in the
        /// <c>validate-self-registration</c> pipeline step.
        /// </para>
        /// </summary>
        public IResourceBuilder<KeycloakResource> WithSelfRegistration()
        {
            var builder = keycloak.ApplicationBuilder;

            var enabled = builder.AddOptionalParameter(EnabledParameterName, "false")
                .WithDescription(
                    "Whether people can create their own accounts (true/false). "
                    + "Needs smtp-enabled true, for the verification mail.");

            builder.Pipeline.AddStep(
                "validate-self-registration",
                async context =>
                {
                    var value = await enabled.Resource.GetValueAsync(context.CancellationToken);

                    if (value is not ("true" or "false"))
                    {
                        throw new InvalidOperationException(
                            $"{EnabledParameterName} must be true or false, in lower case, not '{value}'.");
                    }

                    if (value == "false")
                    {
                        return;
                    }

                    var smtp = builder.Resources.OfType<ParameterResource>()
                        .SingleOrDefault(parameter => parameter.Name == SmtpExtensions.EnabledParameterName);

                    if (smtp is null
                        || !bool.TryParse(await smtp.GetValueAsync(context.CancellationToken), out var mail)
                        || !mail)
                    {
                        throw new InvalidOperationException(
                            $"{EnabledParameterName} is true but {SmtpExtensions.EnabledParameterName} is not. "
                            + "Sign-up sends a verification mail, so turn mail on first, or set "
                            + $"{EnabledParameterName} to false.");
                    }
                },
                dependsOn: WellKnownPipelineSteps.ProcessParameters,
                requiredBy: WellKnownPipelineSteps.BuildPrereq);

            return keycloak.WithRealmVariable(RealmVariable, ReferenceExpression.Create($"{enabled.Resource}"));
        }
    }
}
