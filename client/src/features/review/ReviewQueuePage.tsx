import { Anchor, Box } from '@mantine/core'
import { Link } from 'react-router'
import { NeedsYouPage } from '../teamHome/NeedsYouList'
import { useReviewLiveUpdates } from './reviewApi'
import { useNow } from './useNow'

/** `/review-queue`: the "Needs you" list opened on reviews. Every review, with the filters and who has each, is the list at `/reviews`. */
export function ReviewQueuePage() {
  useReviewLiveUpdates()
  return (
    <Box p="md">
      <NeedsYouPage category="reviews" now={useNow()}>
        <Anchor component={Link} to="/reviews" size="sm">Every review, with filters and who has each</Anchor>
      </NeedsYouPage>
    </Box>
  )
}
