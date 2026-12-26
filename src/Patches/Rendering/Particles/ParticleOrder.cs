namespace Potato;

// Unity keeps simulating and drawing the particle rows, so their random numbers and pixels stay stock. Of all rows with the
// same depth stock draws them first, before it copies the screen for blended images. The batch copies at queue 2999 and draws
// at 3000 and 3001, so an earlier queue keeps that order, and other rows of the depth can join the batch.
internal sealed partial class DecoStore
{
    private void OrderParticles(int queue)
    {
        for (int id = 0; id < Count; id++)
            if (states[id].Native is scrParticleDecoration { particleSystem: { } system } && system)
                system.GetComponent<UnityEngine.ParticleSystemRenderer>().material.renderQueue = queue;
    }
}
